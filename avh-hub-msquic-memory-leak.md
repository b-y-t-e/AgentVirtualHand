# AVH Hub memory leak on Windows

**Investigation date** 2026-11-26  
**Status** Fixed in the build: every win-x64 publish (`build.py`, `deploy.py`) ships MsQuic 2.6.4 built with the Microsoft patch. Verified 2026-11-26 with a 2048-failure test (below). Not yet released.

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

- Sources: a full MsQuic clone in `..\msquic`, branch `avh/v2.6.4` = `v2.6.4` + cherry-pick of the PR #6333 commit (`cf4f25348`) + a build commit. `tools/build_msquic.py` builds the Schannel x64 DLL from it into `native/msquic/win-x64/msquic.dll`, which is committed in the repo. It turns off `/analyze`, whose false C28020 in `crypto_tls.c` fails the `/WX` build with VS 2022, and drops the checked-in PGO profile, which this linker rejects (LNK1268). Neither change touches the generated code paths. The DLL is unsigned.
- `Directory.Build.targets`: on every self-contained win-x64 publish it puts that DLL (or `-p:AvhMsQuicPath=...`) beside the exe instead of the runtime's copy. `deploy.py` refuses to release an app whose `msquic.dll` differs from it.
- Applies to every Windows app (hub, host, assist, assist-safe, link): they share the same MsQuic and `build.py` publishes them into one folder.

### Verification (2026-11-26, isolated loopback test, 2048 failed connections)

| MsQuic | after 512 | after 1024 | after 2048 |
| --- | ---: | ---: | ---: |
| 2.5.12 runtime (what the Hub shipped) | 72.8 MiB | 109.5 MiB | 183.5 MiB |
| 2.6.4 + patch | 37.5 MiB | 37.6 MiB | 37.9 MiB |

Both started at about 13.5 MiB. In the 512-failure run, official 2.6.4 and a local 2.6.4 build without the patch grew exactly like 2.5.12 (+58.6 MiB); only the patch removes the growth. The patched DLL completes real QUIC handshakes, and a published `avh.exe` loads it from beside the exe (2.6.4.0) and brings the link up.

Still to do: release the build, then watch the installed Hub's private commit over a day of real use.

## Local evidence

These paths refer to the machine where the checks ran.

- Windows allocation trace: `%LOCALAPPDATA%\Temp\avh-memory-20261126-103347\virtual.etl`
- Memory test logs: `%LOCALAPPDATA%\Temp\avh-quic-repro-20261126\repro\`
- Staged Windows x64 Hub: `%LOCALAPPDATA%\Temp\avh-quic-repro-20261126\published-hub-patched\`
