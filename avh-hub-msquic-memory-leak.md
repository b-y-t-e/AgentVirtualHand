# AVH Hub memory leak on Windows

**Investigation date** 2026-11-26  
**Status** Fixed by Tailcat.Link 0.5.12, which ships its own msquic 2.6.4 + the Microsoft patch, built against OpenSSL (Windows 10 and 11), product version `2.6.4.0-tailcat`. All five apps use it since 2026-11-26. Not yet released.

## Impact on the running Hub

The installed AVH Hub 0.1.1.0 was running as PID 34320 with MsQuic 2.5.12.161031966. Windows reported virtual memory exhaustion at 09:37 and identified the Hub as the largest consumer at 73.90 GiB of private committed memory. At 12:02, the same process held 76.33 GiB of private commit and 1,627 MiB of resident RAM. System commit was 189.13 GiB of a 191.72 GiB limit.

The address map contained 4,724 identical private read/write committed regions of 16,502,784 bytes each, totaling 72.61 GiB. The .NET GC reported about 80 MB of committed memory.

## Diagnosis

Windows Performance Recorder captured a new allocation at 10:34:50.032. The stack led from `TailcatNode.CreateAsync()` through `System.Net.Quic.QuicListener.ListenAsync()` to `msquic.dll`. A later address map showed that allocation still present, with a committed region of the same size as the 4,724 matching regions. The trace identifies where the sampled allocation originated.

The isolated test showed that MsQuic could retain memory after the QUIC connection cycle completed. Microsoft's patch releases Windows I/O completion resources left behind by a failed connection attempt. Applying that single patch to the same MsQuic 2.6.4 Schannel build removed the sustained increase in the isolated test. This supports the patch as a fix for the observed leak. [Microsoft MsQuic pull request #6333](https://github.com/microsoft/msquic/pull/6333)

## Verification

Private committed memory in an isolated loopback test after 64 cycles and a settling period. All variants started at approximately 8 MiB.

| MsQuic variant | Settled private commit |
| --- | ---: |
| 2.5.12 official, version used by the installed Hub | 141.7 MiB |
| 2.6.4 official | 146.3 MiB |
| 2.6.4 local Schannel build without the patch | 146.6 MiB |
| 2.6.4 local Schannel build with the patch | 19.2 MiB |
| Patched DLL taken from the staged Hub build | 19.0 MiB |

## Build and deployment status

- Tailcat.Link 0.5.12 carries `msquic.dll` (x64, x86, arm64) built from MsQuic `v2.6.4` with the PR #6333 commit cherry-picked, against OpenSSL, so one DLL gives QUIC on Windows 10 and 11. Its `buildTransitive` targets put it beside the exe, drop the runtime's copy and set `System.Net.Quic.AppLocalMsQuic`.
- Our own interim build (Schannel, Windows 11 only: `native/msquic`, `tools/build_msquic.py`, `Directory.Build.targets`) was removed so it cannot overwrite the package's DLL.
- Checked 2026-11-26: every win-x64 publish (hub, host, link, assist, assist-safe) has `msquic.dll` 2.6.4.0-tailcat beside the exe, and a running `avh-hub.exe` loads it. `deploy.py` refuses to release an app whose `msquic.dll` lacks the `-tailcat` version.

### Verification (2026-11-26, isolated loopback test, 2048 failed connections)

| MsQuic | after 512 | after 1024 | after 2048 |
| --- | ---: | ---: | ---: |
| 2.5.12 runtime (what the Hub shipped) | 72.8 MiB | 109.5 MiB | 183.5 MiB |
| 2.6.4 + patch (Schannel, interim build) | 37.5 MiB | 37.6 MiB | 37.9 MiB |

Both started at about 13.5 MiB. In the 512-failure run, official 2.6.4 and a local 2.6.4 build without the patch grew exactly like 2.5.12 (+58.6 MiB); only the patch removes the growth. The patched DLL completes real QUIC handshakes, and a published `avh.exe` loads it from beside the exe (2.6.4.0) and brings the link up.

Still to do: release the build, then watch the installed Hub's private commit over a day of real use.

## Local evidence

These paths refer to the machine where the checks ran.

- Windows allocation trace: `%LOCALAPPDATA%\Temp\avh-memory-20261126-103347\virtual.etl`
- Memory test logs: `%LOCALAPPDATA%\Temp\avh-quic-repro-20261126\repro\`
- Staged Windows x64 Hub: `%LOCALAPPDATA%\Temp\avh-quic-repro-20261126\published-hub-patched\`
