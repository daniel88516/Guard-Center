# UAC Guard

UAC Guard uses gsudo's explicit credentials cache to let Codex run authorized
administrator commands without a UAC prompt for every command. It does not
elevate the ChatGPT GUI, disable UAC, or change `EnableLUA`.

The status overview provides a one-click install/repair action. After one UAC
approval, it installs gsudo from the official 2.6.1 x64 MSI embedded in the
application, verifying its pinned SHA-256 before execution. The portable
distribution includes the .NET runtime too; initialization does not require
winget, a working package source, or an internet download. If a developer build
omits the embedded MSI, online winget and a verified official release download
are retained as fallbacks. It then verifies the
expected gsudo executable exists and deploys the
protected host, ACL, and scheduled task. Session start/stop controls remain
separate from package and component setup.

When moving the portable executable to a new PC, run install/repair once on
that PC. Windows-installed gsudo, protected host files, and the authorization
task are machine-local and are not transferred with the portable executable.
Choose **一鍵初始化這台電腦** in the status overview, or **初始化並建立 gsudo**
under management actions. Both use the same setup flow. After installing,
the app verifies readiness, starts the selected authorization mode, and checks
that the session is active. If Codex is closed, initialization completes and
authorization starts when Codex opens. Codex must already be installed; setup
does not install or sign in to another application for the user.

## Authorization modes

### Codex process lifecycle (recommended)

Guard Center detects the Codex app-server automatically and starts the
pre-authorized task without another UAC prompt. The cache is bound to that PID
and its children. When Codex exits, the protected helper revokes the cache;
when Codex starts again, Guard Center automatically binds the new PID.

Detection follows the installed desktop app's main `ChatGPT.exe` process to its
`codex.exe app-server` child, including CLI binaries in the per-user runtime
directory. Independent app-servers started by tunnels or automation tools are
excluded even when they are newer. Status checks also reject a session bound
to a different server.

### Guard Center lifecycle (high risk)

Guard Center automatically starts a pre-authorized Highest Privileges task at
launch. A protected helper creates a `-p 0` gsudo cache and monitors the current
Guard Center PID. Codex may restart without losing access. When Guard Center
fully exits, the helper revokes the cache; the application also performs a
best-effort revocation during normal shutdown.

This mode is deliberately broader: while it is active, another process running
as the same Windows user can also request elevation through gsudo. The UI shows
this boundary and requires explicit confirmation before enabling the mode.

## Agent behavior

The project-root `AGENTS.md` tells Codex to inspect `gsudo status --json` at
standard integrity before each command. When a cache exists, all commands go
through gsudo; otherwise ordinary work continues at standard integrity. Codex
consumes only a cache created by UAC Guard and must never create or broaden
the cache itself.

## Verification

The lifecycle prototype was started through the scheduled task, then consumed
by a medium-integrity PowerShell whose parent was not Codex. A genuine
administrator-only `fltmc filters` command completed through gsudo with exit
code zero and no new UAC prompt.
