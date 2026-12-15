# Code signing setup (SignPath Foundation)

MacDock's release builds are signed for free by the SignPath Foundation. The workflow in
`.github/workflows/release.yml` signs only after a maintainer approves each request in SignPath.

## One-time setup

1. Create your SignPath account from the "Welcome to SignPath" mail, with two-factor sign-in on,
   and accept the invitation to the **MacDock [OSS]** organization.
2. Only then confirm the CI user's address from the second SignPath mail.
3. In SignPath, in the MacDock [OSS] organization (skip what SignPath already made):
   - Create a project for MacDock and link the predefined **GitHub.com** trusted build system to it.
   - Add `artifact-configuration.xml` from this folder as the project's default artifact configuration.
   - Create a signing policy that uses the test certificate, with manual approval. Make yourself the
     approver and the CI user a submitter.
   - Create an API token for the CI user.
4. In GitHub: repository Settings > Secrets and variables > Actions:
   - Secret `SIGNPATH_API_TOKEN`: the CI user's API token.
   - Variables `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_POLICY_SLUG`
     (from SignPath), and `SIGNPATH_TEST_CERT` set to `true`.
5. Actions > Release build > Run workflow. Approve the two requests in SignPath
   (MacDock.exe first, then the installer). Each waits up to an hour for approval.
6. Tell SignPath the test signing works, so they can review it and issue the real certificate.
7. When the real certificate is in: point `SIGNPATH_POLICY_SLUG` at the release signing policy and
   delete `SIGNPATH_TEST_CERT`. From then on, pushing a tag like `v3.4.2` gives a signed draft release.

Docs: [artifact configuration](https://docs.signpath.io/artifact-configuration/reference),
[GitHub Actions](https://docs.signpath.io/trusted-build-systems/github).
