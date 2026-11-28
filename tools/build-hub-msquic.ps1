#Requires -Version 5.1
<#
.SYNOPSIS
Builds the MsQuic receive-buffer leak backport for the Windows x64 Hub.
.DESCRIPTION
Requires Git, CMake, Visual Studio 2022 C++ Build Tools and a Windows SDK.
Pass the returned DLL path as -p:HubMsQuicPath=... when publishing the Hub
as a self-contained, single-file win-x64 application. The DLL is unsigned.
#>
[CmdletBinding()]
param(
    [string] $CMake = 'cmake'
)

$ErrorActionPreference = 'Stop'

function Invoke-Checked([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "$Command failed with exit code $LASTEXITCODE."
    }
}

$work = Join-Path ([IO.Path]::GetTempPath()) "avh-msquic-$([guid]::NewGuid().ToString('N'))"
$work = (New-Item -ItemType Directory -Path $work).FullName
$source = Join-Path $work 'source'
$build = Join-Path $work 'build'
$upstream = 'https://github.com/microsoft/msquic.git'
$releaseCommit = '4504c53564948c8075d6854a08c77e574c5cd3f9'
$fixCommit = 'cf4f2534863306f1c556cead07ba8199875c3c78'

Invoke-Checked git @('clone', '--depth', '1', '--branch', 'v2.6.4', $upstream, $source)
$head = & git -C $source rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -ne $releaseCommit) {
    throw 'Unexpected MsQuic v2.6.4 revision.'
}
Invoke-Checked git @('-C', $source, 'fetch', '--depth', '2', 'origin', $fixCommit)
Invoke-Checked git @('-C', $source, 'cherry-pick', '--no-commit', $fixCommit)
Invoke-Checked git @('-C', $source, 'submodule', 'update', '--init', '--depth', '1', 'submodules/xdp-for-windows')

# Upstream static analysis and the prebuilt PGO profile depend on its own MSVC
# configuration. Omit them and link without LTCG for this local backport build.
$coreCmake = Join-Path $source 'src\core\CMakeLists.txt'
$core = [IO.File]::ReadAllText($coreCmake).Replace('target_compile_options(core PRIVATE /analyze)', 'target_compile_options(core PRIVATE /analyze-)')
[IO.File]::WriteAllText($coreCmake, $core)
$rootCmake = Join-Path $source 'CMakeLists.txt'
$root = [IO.File]::ReadAllText($rootCmake).Replace(' /GL /Zi', ' /Zi').Replace(' /LTCG /IGNORE:4075', '')
$root = $root -replace '(?m)^([ \t]*)set\(CMAKE_SHARED_LINKER_FLAGS_RELEASE [^\r\n]* /USEPROFILE[^\r\n]*\r?$', '$1# No prebuilt PGO profile in the local build.'
[IO.File]::WriteAllText($rootCmake, $root)

Invoke-Checked $CMake @('-S', $source, '-B', $build, '-G', 'Visual Studio 17 2022', '-A', 'x64', '-DQUIC_TLS_LIB=schannel', '-DQUIC_SOURCE_LINK=OFF')
Invoke-Checked $CMake @('--build', $build, '--config', 'Release', '--target', 'msquic', '--parallel', '1', '--', '/p:CL_MPCount=2')
(Get-Item -LiteralPath (Join-Path $build 'bin\Release\msquic.dll')).FullName
