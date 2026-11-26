# CLAUDE.md

Guidance for working in this repository.

## What this is

AVH is an emergency remote-control tool. A **host** app runs on the machine to be controlled and
exposes it over **Tailcat.Link** (no IP, no open port). A **client** connects and runs shell
commands and file operations. There are two clients: a windowed hub and a text CLI.

Three projects, one solution (`AgentVirtualHand.slnx`), .NET 10, Tailcat.Link **0.5.10** (NuGet):

- `src/AgentVirtualHand` -> builds **`avh`** (host GUI, and `--headless` mode). Avalonia + Kestrel.
- `src/AgentVirtualHand.Hub` -> builds **`avh-hub`** (windowed client, list of machines).
- `src/AgentVirtualHand.Link` -> builds **`avh-link`** (text client for one machine).
- `src/AgentVirtualHand.Assist` -> builds **`avh-assist`** (minimal support screen). Avalonia + Kestrel.
- `src/AgentVirtualHand.Assist.Safe` -> builds **`avh-assist-safe`**: no sources of its own, links every
  Assist file and defines `ASSIST_SAFE` (always read-only). **Edit the Assist originals.** A new folder of
  `.cs` files in Assist must also be added to its `<Compile Include>` list.

Some files live in the host project and are linked into the clients via `<Compile Include>` /
`<AvaloniaResource Include>`. **Edit the original, not a copy**:

- hub + link: `Server/LinkProtocol.cs`, `Server/ExecLimits.cs`
- hub only: `Server/LinkQuery.cs`, `Server/ExecScript.cs`, `Server/BomText.cs`,
  `Services/PasswordGate.cs`, `Services/AppPaths.cs`, `Services/SingleInstance.cs`,
  `ViewModels/LockViewModel.cs`, `Styles/Theme.axaml`

## Build and release

```bash
dotnet build -c Release AgentVirtualHand.slnx    # build all three
python build.py                                  # standalone single-file exes -> publish/win-x64
python build.py --only host --clean              # one app; --rid linux-x64 for Linux
```

Releases of hub + assist go to https://greysource.eu/avh/ (landing page in `site/`):

```bash
python deploy.py --build          # bump version.txt, publish, Velopack Setup.exe + portable zip, upload all
python deploy.py --build --local --no-bump   # build into artifacts/ only, nothing uploaded
python deploy.py                  # site only;  --preview serves it on http://localhost:8041/avh/
```

`version.txt` is the single version (`Directory.Build.props`); commit it after a deploy. Needs `vpk`
(`dotnet tool install -g vpk`) and `ftp_credentials.json` in the root - git-ignored, the repo is public.
Auto-update (`AppUpdates`, Hub project, linked into Assist) only works in the Setup install: it checks
`/avh/updates/<hub|assist>/` at start and every 30 min, downloads in the background and shows
"Restart to update" - never applies on its own, since restarting cuts connections. Keep `artifacts/velopack/`
between releases: vpk builds delta packages from it.

On Windows the publish folder also gets `msquic.dll` (from the package's `buildTransitive` targets).
It must ship next to the exe; without it QUIC is missing and every session silently uses the relay.
For win-x64, `build.py` and `deploy.py` replace it with our own build of MsQuic 2.6.4 + the IOCP leak fix
(microsoft/msquic#6333, not in any release yet): the stock one keeps memory for every failed QUIC connection
attempt, and the hub grew to ~75 GiB. The DLL is committed in `native/msquic/win-x64/` and
`Directory.Build.targets` swaps it in on every self-contained win-x64 publish; `deploy.py` refuses to release an app
whose `msquic.dll` is not that file. Sources: full clone `..\msquic` (branch `avh/v2.6.4`, pull/rebase-able);
rebuild with `python tools/build_msquic.py` (needs git, CMake, VS 2022 C++ tools), see `native/msquic/README.md`.
Drop all of this once an official MsQuic release contains the fix.

Always stop running processes before publishing (the exe locks its own file):
`Get-Process avh,avh-hub,avh-link | Stop-Process -Force`.

## How the pieces fit

- **Transport vs API.** Tailcat.Link is only transport. The host runs a Kestrel HTTP server on
  `127.0.0.1` on a **system-assigned port**; `LinkHost` forwards link requests to it with the
  peer's session token. Exec, fs and session logic live once, in `RemoteHttpServer`.
- **Two wire formats in one handler** (`LinkHost.HandleAsync`, helpers in `LinkWire`):
  - **empty metadata = legacy** (`avh-link` and its daemon): the whole `LinkRequest` JSON, body
    included, is the content; the reply is a whole `LinkResponse` JSON. Buffered in memory.
  - **metadata present = streaming** (hub): the envelope without body travels in
    `LinkContent.Metadata`, the body is the content stream of any size.
  Keep both working - `avh-link` has not moved to streaming.
- **Streamed files bypass loopback.** In the streaming path `fs/upload` and `fs/download`
  (`LinkFileRoutes`) are handled directly by `StreamedFileTransfers`: upload goes to a `~<guid>.tmp`
  next to the target and is renamed at the end; download streams from disk. They skip the loopback
  `AuthFilter`, so they do their own audit and wrap the file in `SessionBoundStream`, which throws
  `AccessClosedException` once the session is gone or its token changed. Everything else still goes
  through loopback.
- **Hub side** (`LinkConnection`): uploads are spooled to a delete-on-close temp file so the
  library can rewind and resume after a relay blip; downloads are copied 1:1 into the HTTP response
  with `Content-Length`; small bodies are buffered so they can be logged.
- **Exec limits** (`ExecLimits`): one link round-trip must return within ~30 s. Response hold is
  capped at 25 s (`MaxResponseHoldSeconds`, the `wait=` long-poll on `/api/exec/{id}`), and a sync
  `exec` at 22 s (`MaxSyncExecSeconds`, leaving time to drain output). Host, HelpText, PromptBuilder
  and `avh-link` usage all read these constants - never hard-code the numbers.
- **Output memory** (`BoundedOutput`): stdout/stderr keep at most `MaxOutputCharsPerStream` chars
  (`stdoutTruncated`/`stderrTruncated`), and only the last `MaxCompletedBackgroundProcesses` finished
  background results are kept. A grandchild (`srv &`, `start /b`) can hold the pipe after the shell
  exits; once a result is returned (sync exec) or dropped (eviction, `KillAll`) its buffer is
  `Detach`ed and the pipe is only drained, never closed from our side (no EPIPE for the grandchild).
- **Scripts.** `exec` accepts `command`, `script` or `scriptBase64`. `PreparedCommand` writes a
  script to a private temp dir (`CreateTempSubdirectory`, 0700 on Unix) and `ShellDialect` decides
  how each shell runs it (extension, encoding, exit code). Process output is split into lines by
  `OutputLineDecoder` (handles UTF-16 output from native tools).
- **Multi-peer.** `TailcatLink.HostManyAsync` -> `ILinkHost`; several clients pair at once.
  `SessionManager` keeps one session per peer key: own token, own time window. Cutting one off
  does not touch the others.
- **Invite codes are single-use** (`InvitationRequest { SingleUse = true }`). Using one grants a
  session immediately (`PeerJoined` -> `SessionManager.Open`) and the code disappears from the UI.
  A paired machine without a session can be let in again from the host window (`AdmitMachine`).
- **Isolation in the hub.** Each connection = its own loopback port + own bearer token + own
  Tailcat pairing folder (`links/<id>`). `PromptBuilder` bakes one machine's URL and token into
  the model prompt, so a prompt for one machine cannot reach another.

- **avh-assist is its own project/exe** (`src/AgentVirtualHand.Assist`, `AssistViewModel` +
  `AssistWindow`), not a flag on the host. It links the host engine via `Server\*.cs` (and
  `SingleInstance.cs`, using the same `"avh-host"` mutex so host and assist never run at once -
  they share the Tailcat pairing file). It starts the link itself, keeps a valid invite code up,
  auto-admits every peer for the app's lifetime (`SessionManager.SessionDuration` set huge), and
  shows the code (with a Copy button) and a connected count. On Windows it also shows screen-view
  and input-control consent checkboxes, a desktop activity indicator, and recent desktop operations.
- **Screen + UI control** (`src/AgentVirtualHand.Assist/Desktop/`, Windows only): `DesktopApi` adds
  `/api/screen/*` and `/api/ui/*` through `RemoteHttpServer.ExtraEndpoints` (+ `ExtraHelp` for
  `/api/help`), so they sit behind the same `AuthFilter`. Consent is `DesktopAccess`, set **only** by the
  two checkboxes in the assist window (view; control needs view), in memory, off after restart - never
  add an endpoint or env var that turns it on. UI Automation (`UiTree`, COM via
  `Interop.UIAutomationClient`) gives refs `[N]` for actions; GDI capture + SkiaSharp for shots;
  `SendInput` for mouse/keys; OCR = built-in `Windows.Media.Ocr` driven through Windows PowerShell 5.1
  (no extra libraries). `x`/`y` in actions are pixels of the caller's last shot (`ShotFrame`, per peer).
  Every read and action goes to `Audit` and to the activity list in the window; typed text is logged
  only as a length. UIA is created lazily on a request (MTA) thread, never on the UI thread.
  Minimal-API handlers taking only `HttpContext` must be cast to `Delegate` or the `IResult` is dropped
  (ASP0016). Bodies are parsed regardless of Content-Type (`curl -d` sends form-urlencoded).
- **Read-only mode** (`Server/ChangeGate.cs`, `Assist/Safety/`, `Assist/Diagnostics/`): `RemoteHttpServer.Changes`
  and `LinkHost.Changes` take an `IChangeGate`; when closed, `exec`, `exec/start`, stdin and `fs/write|upload|
  mkdir|delete|move` (and the streamed upload, which skips loopback) answer `403 {readOnly:true}`. No gate =
  always open (plain host). In avh-assist the gate is `ChangeAccess`, opened **only** by the "Allow changes"
  checkbox (15 min / 1 h / 4 h / until unticked, `TimeProvider`-driven); unticking or expiry also
  `KillAll`s. avh-assist-safe can never open it and hides mouse/keyboard control. Reads stay open:
  `fs/list|read|download`, `/api/diag/*` (fixed PowerShell 5.1 scripts in `DiagTools`; arguments are
  validated and reach the script only as base64 JSON - never splice them into script text) and
  `/api/sql/query` (`SqlReadGuard` allow-list + a transaction that is always rolled back + a
  `CURRENT_TRANSACTION_ID()` check). New diag tools must only read. Never add an endpoint or env var that
  opens the gate. Assist editions set `InvariantGlobalization=false` - SqlClient throws in invariant mode.
  avh-assist-safe has its own update channel (`assist-safe`) and startup entry (`AssistEdition`): it must
  never update into the full edition.
- **Self-wipe** (`SelfWipe`): if env var `AVH_ASSIST_WIPEWORD` is set, typing that word in the window
  cuts everyone off, stops the link, closes, and deletes the running `avh-assist.exe` + the adjacent
  `msquic.dll` (and the folder if empty). A detached `cmd`/`sh` waits for the process to exit (the
  exe is locked while running) then deletes, then deletes itself. Scope is only those two files - no
  logs or anything else. The word is never hard-coded (public repo); no env var = feature off.

## Security rules - do not regress

- In avh-assist anything that changes the machine goes through the change gate; read-only tools and SQL
  must stay read-only (check with the throwaway checks: guard cases, gate timing, 403s, every diag tool).
- Every host endpoint except `/api/status` goes through `AuthFilter`; anything that skips loopback
  (streamed transfers) must check the session itself and stop when it ends.
- HTTP servers bind to `127.0.0.1` only.
- Anything that changes the machine (exec, script, fs write/upload/delete/move) must show up in
  the audit log. Known gaps today: stdin, fs mkdir.
- **Cut off all**, **Stop link**, closing the window and headless Ctrl+C kill all processes;
  single-machine Cut off and session expiry do not (processes are not tied to a session).
- Hub tokens are stored in plain text in `connections.json` - do not spread them further (logs,
  error messages).

## Conventions that matter
- **App icons** live in each project's `Assets/<exe>.ico`, wired as `<ApplicationIcon>` (exe icon)
  and `Icon="/Assets/<exe>.ico"` on the window (taskbar). One cohesive set - shared dark tile,
  per-app glyph + accent - regenerated by `python tools/makeicons.py` (Pillow only).


- **All user-facing text is English** (UI labels, hints, log messages, console output, API
  errors, HelpText, PromptBuilder, CLI usage). Code comments and commit messages are often Polish;
  a few leftover Polish API errors/log lines still exist - translate them when touching that code.
- **Do not rename internal identifiers** without cause: `AppName = "agentvirtualhand"` is the
  Tailcat pairing identity - changing it breaks every existing pairing. Namespaces and class
  names stay `AgentVirtualHand.*` even though the product shows as "AVH".
- **On-disk names are short and neutral**: `%APPDATA%\avh` and `%APPDATA%\avh-hub` (see
  `AppPaths`), `avh.link.json` (see `HiddenLinkStore`), `avh-error.log` next to the exe, temp files
  `~<guid>.tmp`, script dir `avh-*`. Keep new artifacts in the same style.
- **Time-dependent logic takes an injected `TimeProvider`** (see `LockViewModel`,
  `SessionBoundStream`, `LinkHost`) so it can be unit-tested without waiting.
- **State is in memory.** Sessions and host tokens do not survive a host restart - that is intended.

## Testing

There is no test project; checks are throwaway console apps under the scratchpad that link the
real source files and assert with a small `Check` helper. When touching security or timing
(password gate, lock countdown, session expiry, session-bound transfers, folder migration), write
such a check and run it rather than relying on the GUI - GUI automation here cannot reliably type
into a non-foreground window.

End-to-end: run `avh --headless`, grab the printed code, and drive `avh-link` against it (legacy
path). For the streaming path, pair `avh-hub --pair <code>` and hit its loopback URL with `curl`;
check large transfers with a SHA-256 in both directions.

## Gotchas hit before

- Kestrel reads `appsettings.json` from the working directory as its own config; a stray one
  next to the exe added a phantom endpoint. `builder.Configuration.Sources.Clear()` prevents it.
- The Fluent theme draws its own focus border on `TextBox`; plain selectors lose to it. Text-box
  colors/thickness are set via `TextControl*` resource keys in `App.axaml`.
- Raw string literals (`$$"""..."""`) do **not** process `\\` - a doubled backslash stays doubled,
  which is exactly the correct JSON form in HelpText/PromptBuilder examples. In `$$` literals,
  constants are interpolated with `{{...}}`.
- `HeartbeatInterval` is set to **5 s** on both ends (`LinkHost`, `LinkConnection`), below Tailcat's
  ~10 s silence threshold. The default 15 s let an idle relayed link drop and reconnect every 10 s.
  Do not raise it back without re-checking idle behaviour over the relay.
- Tailcat.Link is consumed only as a NuGet package - do not add a project reference to its source.
  Its changelog is the package release notes; 0.5.2+ keeps relay sessions alive through cuts.
- Tailcat.Link rejects a `LinkContent` with an empty `ContentType`; `LinkWire` always defaults to
  `application/octet-stream` (the real type rides in the envelope).
- `MediaTypeHeaderValue`'s constructor throws on `application/json; charset=utf-8`; use `TryParse`
  when forwarding a client's content type.
- A script sent as UTF-8 with BOM starts with U+FEFF, which breaks the first command in `.sh`/`.cmd`;
  `PreparedCommand` strips it.
