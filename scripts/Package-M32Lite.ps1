[CmdletBinding()]
param([ValidatePattern('^ProjectEcho-win-x64-[A-Za-z0-9.-]+$')][string]$ReleaseName = 'ProjectEcho-win-x64-20261201-M3.2-Lite')
& (Join-Path $PSScriptRoot 'Package-LiteRelease.ps1') -Version M3.2 -ReleaseName $ReleaseName
