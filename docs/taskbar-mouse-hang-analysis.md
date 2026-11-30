# Dock 消失、恢复原生任务栏后鼠标移动触发未响应：根因分析与修复清单

日期：2026-11-30。

## 结论与证据范围

源码确认存在 Explorer/AppBar 同步调用阻塞 UI、Rust 注册锁与退出相互等待、清理期间继续执行动画回调，以及缩放位图未主动释放等风险，已完成针对性修复。

尚未取得故障现场转储，也未操作当前运行的 Dock 复现。因此以下是源码支持的故障链路，不能认定为现场唯一根因。鼠标移动可能只是触发 Windows 检测此前已经停滞的消息循环。

项目包含 C# 与 Rust 两套独立可执行程序，没有本链路的 C#→Rust DLL、Tokio/block_on 或 Dispatcher.Invoke 跨语言循环。没有发现安装 WH_MOUSE_LL；C# 主要轮询光标并处理窗口鼠标事件，Rust 使用 WM_MOUSEMOVE。

## 修改前定位的问题

| 文件、函数 | 问题及卡死风险 | 修改 |
| --- | --- | --- |
| `mac-dock/MacDock.cs`：TaskbarControl.Hide/Reapply/Restore、ReserveBottom、ReleaseBottom；`mac-dock/TopBar.cs`：ReserveScreenSpace、ReleaseScreenSpace | UI 路径同步调用 SHAppBarMessage；恢复时广播 SendMessageTimeout，总等待可能累积 | 新增 ShellWorker，将状态变更串行交给后台；只通知 Shell_TrayWnd |
| `mac-dock-rs/src/sys.rs`：appbar_reserve；`src/main.rs`：reserve、release_reservations、do_quit | 原先注册操作启动多个后台线程；REG 锁覆盖 SHAppBarMessage，退出 UI 可能等待同锁 | 新增 shell 工作队列；UI 不进入等待 REG 的路径，不再每次注册启动线程 |
| `mac-dock/MacDock.cs`：DockForm.Dispose；`mac-dock/Anim.cs`：VsyncDriver | 原来释放图像等资源后才停止定时器；已排队委托缺少释放状态保护 | 先置 stopping、停刷新和动画，再释放；已排队帧检查 closing/IsDisposed/Disposing |
| `mac-dock-rs/src/dock.rs`：set_fullscreen、set_disabled、on_move | 隐藏后残留拖拽、捕获、悬停和提示状态 | 隐藏、禁用、全屏及捕获取消时清状态；不可见时跳过移动处理 |
| `mac-dock/MacDock.cs`：DrawIcon、RebuildItems0、RefreshIcons | 缩放 Bitmap 只清空字典，Item 重建也丢弃缓存，非托管资源延迟回收 | 缓存淘汰、重建、刷新和销毁时主动 Dispose 自己创建的缩放位图 |

## 对复现顺序的解释

1. 显隐、设置切换、Explorer 恢复或退出开始调整 AppBar 与系统任务栏。
2. 原生任务栏先显示，但注销、布局和通知尚未全部结束。
3. 同步 shell 调用等待时 UI 不再处理消息。Rust 原路径还可能形成“后台持 REG 等 Explorer → Explorer 等 UI → UI 等 REG”的循环。
4. 后续鼠标消息无法处理，Windows 显示未响应。资源清理与动画重入则是另一项独立风险。

## 退出和队列的具体改动

C# OnFormClosing 暂缓真正关闭，先停止动画、刷新、重建和窗口事件监听，清空交互，再提交 AppBar 注销及任务栏恢复；后台完成后 BeginInvoke 关闭。清理期间窗口句柄和消息循环保留，能够回复 Explorer。

Rust do_quit 先置 QUITTING，提交注销、恢复任务栏和工作区清理。后台发 WM_SHELL_CLOSED，UI 才 PostQuitMessage。等待期间窗口过程继续通过 DefWindowProc 回复系统消息，跳过应用定时器、输入和窗口监听业务。

两端队列锁仅用于入队/出队，不覆盖 native 调用；相同键的待执行请求合并，最新请求移到队尾，确保注销占位先于恢复任务栏，退出完成通知最后执行。独立 /restore 命令保持同步，避免尚未恢复就结束进程。

C# ApplyTaskbarSetting 直接提交目标状态，修复快速切换时后台状态尚未更新造成漏提交的问题。两端 Reapply 可以在隐藏尚未完成时重新应用状态。Rust 占位缓存补充显示器右边界，以处理横向分辨率变化。

## 诊断与限制

保留 C# UiStallWatch：每 500ms 检查，超过 1.5s 记录 UI STALL；新增 ShellWorker.Current 状态。Rust 工作线程记录 SHELL begin/end 和耗时。

Watchdog 提供 UI 线程编号和执行标记，不会伪造阻塞 UI 的真实堆栈。若仍发生问题，需要在故障期间采集进程转储，核对 UI、ExplorerWorker 与锁等待栈。

本次没有强行终止 SHAppBarMessage。如果 Explorer 一直不返回，后台清理仍可能等待，但正常退出流程的 UI 不同步等待该调用。强制结束进程或断电不能保证应用内清理执行。

## 验证与产物

- C# release 构建：`powershell -File .\mac-dock\build-only.ps1`。产物 `mac-dock/MacDock.new.exe`；包含应用图标。
- Rust release 构建：工作区内 stable GNU 工具链，`cargo build --release --locked --offline`。产物 `mac-dock-rs/target/release/macdock.exe`。
- `tests/run-shell-worker.ps1` 编译真实 ShellWorker，验证 1,000 次合并、注销/恢复顺序、模拟同步 UI 回发、回发期间再次入队。不调用真实任务栏 API。
- Rust `shell::tests::latest_state_runs_after_prior_cleanup_and_before_barrier` 验证合并及退出屏障顺序。
- `tests/run-responsiveness.ps1`：10 项原有测试全部通过，覆盖后台配置/元数据、图标失效和 Watchdog。最初受限环境拦截 File.Replace；在允许项目 scratch 文件替换的环境重跑通过。
- 最终验证：C# 构建成功；Rust release 构建成功，1 项 Rust 队列测试通过；两端图标检查均为 icon OK (1)；git diff --check 通过。构建仍有编译器警告，无编译错误。构建日志保存在 scratch/csharp-lifecycle-build.log、scratch/rust-lifecycle-build.log 和 scratch/rust-lifecycle-tests.log。

自动测试没有覆盖真实 Explorer 通信或完整桌面交互。本次未部署、未启动新产物、未终止当前 Dock，也未改变系统任务栏；保留仓库原有其它修改及删除。

## 人工回归建议

在测试环境分别运行两套实现，反复隐藏/显示、切换系统任务栏设置、退出恢复任务栏；过程中持续移动鼠标并触发悬停和拖拽。确认清理期间仍能处理消息，退出后工作区正确恢复。

补充全屏切换、睡眠恢复、DPI/显示器/分辨率切换、测试环境 Explorer 重启。持续悬停时观察 GDI 对象及内存是否长期增长。故障发生时保存 UI STALL、SHELL begin/end、shutdown 附近日志和进程转储。
