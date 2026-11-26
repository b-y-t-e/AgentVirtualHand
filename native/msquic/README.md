# msquic.dll with the IOCP leak fix

`win-x64/msquic.dll` is MsQuic 2.6.4 (Schannel, x64) with Microsoft's fix for a leak on every failed
QUIC connection attempt ([microsoft/msquic#6333](https://github.com/microsoft/msquic/pull/6333)), which is
not in any MsQuic release yet. The stock DLL made the hub grow to ~75 GiB. `Directory.Build.targets` puts
this file beside the exe in every self-contained win-x64 publish. Unsigned. MIT license: `LICENSE`.

Sources: a full clone of microsoft/msquic next to this repo (`..\msquic`, or `AVH_MSQUIC_SRC`), branch
`avh/v2.6.4` = tag `v2.6.4` + the fix (cherry-pick of `cf4f25348`) + one build commit (no `/analyze`, no PGO
profile, for the current MSVC). Rebuild with `python tools/build_msquic.py` (creates the clone if missing);
see the script header for moving to a newer MsQuic release. Drop all of this once a release has the fix.
