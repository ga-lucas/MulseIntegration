[CmdletBinding()]
param(
	[string]$RuntimeIdentifier = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
	[switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
$service = Join-Path $repo 'Service\Service.csproj'
$testHost = Join-Path $repo 'Service.WorkerTestHost\Service.WorkerTestHost.csproj'
$hostDll = Join-Path $repo 'Service.WorkerTestHost\bin\Debug\net11.0\Service.WorkerTestHost.dll'
$root = Join-Path ([System.IO.Path]::GetTempPath()) ("mulse-worker-publish-" + [guid]::NewGuid().ToString('N'))
$executable = if ($IsWindows) { 'Mulse.FlowWorker.exe' } else { 'Mulse.FlowWorker' }
$nativeHost = if ($IsWindows) { 'hostfxr.dll' } else { 'libhostfxr.so' }

if (-not ($IsWindows -or $IsLinux)) {
	throw 'This smoke test currently supports Windows and Linux only.'
}

function Invoke-Dotnet {
	param([string[]]$Arguments)
	& dotnet @Arguments
	if ($LASTEXITCODE -ne 0) {
		throw "dotnet failed with exit code $LASTEXITCODE."
	}
}

function Test-PublishedWorker {
	param([string]$Directory, [bool]$SelfContained)
	$worker = Join-Path $Directory 'flow-worker'
	foreach ($name in @($executable, 'Mulse.FlowWorker.dll', 'Mulse.FlowWorker.deps.json', 'Mulse.FlowWorker.runtimeconfig.json')) {
		if (-not (Test-Path -LiteralPath (Join-Path $worker $name) -PathType Leaf)) {
			throw "Missing published worker file: $name"
		}
	}
	foreach ($name in @($executable, 'Mulse.FlowWorker.deps.json', 'Mulse.FlowWorker.runtimeconfig.json')) {
		if (Test-Path -LiteralPath (Join-Path $Directory $name)) {
			throw "Unexpected worker file in service output root: $name"
		}
	}
	$hasRuntime = Test-Path -LiteralPath (Join-Path $worker $nativeHost) -PathType Leaf
	if ($hasRuntime -ne $SelfContained) {
		throw "Unexpected worker runtime layout in $worker."
	}
	Invoke-Dotnet @($hostDll, 'published-smoke', (Join-Path $worker $executable))
}

function Test-CopilotRuntimeFiles {
	param([string]$Directory)
	$relative = Join-Path (Join-Path 'runtimes' $RuntimeIdentifier) 'native'
	$source = Join-Path (Join-Path $repo 'Service\bin\Release\net11.0') (Join-Path $RuntimeIdentifier $relative)
	$destination = Join-Path $Directory $relative
	$cli = if ($IsWindows) { 'copilot.exe' } else { 'copilot' }
	if (-not (Test-Path -LiteralPath (Join-Path $source $cli) -PathType Leaf)) {
		throw "Missing built Copilot runtime at $source."
	}
	foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File) {
		if ($file.Name -eq '.copilot-runtime-assets') { continue }
		$relativeFile = [System.IO.Path]::GetRelativePath($source, $file.FullName)
		$published = Join-Path $destination $relativeFile
		if (-not (Test-Path -LiteralPath $published -PathType Leaf)) {
			throw "Missing published Copilot runtime file: $relativeFile"
		}
		if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $published).Hash) {
			throw "Published Copilot runtime file differs from build output: $relativeFile"
		}
	}
}

try {
	New-Item -ItemType Directory -Path $root -ErrorAction Stop | Out-Null
	Invoke-Dotnet @('build', $testHost, '-c', 'Debug', '-v', 'minimal')
	$cases = @(
		@{ Name = 'framework'; SelfContained = $false; SingleFile = $false },
		@{ Name = 'self-contained'; SelfContained = $true; SingleFile = $false },
		@{ Name = 'single-file'; SelfContained = $true; SingleFile = $true }
	)
	foreach ($case in $cases) {
		$output = Join-Path $root $case.Name
		$selfContained = $case.SelfContained.ToString().ToLowerInvariant()
		$singleFile = $case.SingleFile.ToString().ToLowerInvariant()
		$arguments = @('publish', $service, '-c', 'Release', '-r', $RuntimeIdentifier,
			'--self-contained', $selfContained, "-p:PublishSingleFile=$singleFile", '-warnaserror:NETSDK1236,IL3000', '-o', $output, '-v', 'minimal')
		Write-Host "Checking $($case.Name) publish for $RuntimeIdentifier"
		Invoke-Dotnet $arguments
		Test-PublishedWorker $output $case.SelfContained
		if ($case.SingleFile) { Test-CopilotRuntimeFiles $output }
		if ($case.Name -eq 'framework') {
			Invoke-Dotnet $arguments
			Test-PublishedWorker $output $case.SelfContained
		}
	}
	Write-Host 'All published worker checks passed.'
}
finally {
	if ($KeepArtifacts) {
		Write-Host "Worker publish artifacts: $root"
	}
	elseif (Test-Path -LiteralPath $root -PathType Container) {
		$resolvedRoot = (Resolve-Path -LiteralPath $root).Path
		if ($resolvedRoot -ne [System.IO.Path]::GetFullPath($root)) {
			throw "Refusing to remove unexpected artifact path: $resolvedRoot"
		}
		Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
	}
}
