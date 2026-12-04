[CmdletBinding()]
param([ValidatePattern('^ProjectEcho-win-x64-[A-Za-z0-9.-]+$')][string]$ReleaseName = 'ProjectEcho-win-x64-20261204-M3.3-Lite')
& (Join-Path $PSScriptRoot 'Package-LiteRelease.ps1') -Version M3.3 -ReleaseName $ReleaseName
