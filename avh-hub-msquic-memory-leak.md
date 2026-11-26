# AVH Hub memory leak on Windows

**Investigation date** 2026-11-26  
**Status** A Windows x64 build with the MsQuic backport is staged locally. The isolated memory test passed. A longer test on real AVH sessions and deployment remain pending.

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

- [Build script](../tools/build-hub-msquic.ps1) builds MsQuic 2.6.4 with the Microsoft patch for Windows x64. The resulting DLL is unsigned.
- [Hub project](../src/AgentVirtualHand.Hub/AgentVirtualHand.Hub.csproj) accepts `HubMsQuicPath` for a self-contained Windows x64 single-file publish. With this property set, the output includes the supplied DLL beside the executable and configures the runtime to load the app-local MsQuic.
- The patched build was produced in a separate output directory. The installed Hub still used the original DLL at the last check.

## Local evidence

These paths refer to the machine where the checks ran.

- Windows allocation trace: `%LOCALAPPDATA%\Temp\avh-memory-20261126-103347\virtual.etl`
- Memory test logs: `%LOCALAPPDATA%\Temp\avh-quic-repro-20261126\repro\`
- Staged Windows x64 Hub: `%LOCALAPPDATA%\Temp\avh-quic-repro-20261126\published-hub-patched\`
