#requires -version 5.1
<#
.SYNOPSIS
    Downloads Twitch VOD/clip chat logs with TwitchDownloaderCLI.

.DESCRIPTION
    Accepts a list of Twitch VOD/clip URLs, bare IDs, VOD file paths, or .txt
    list files (one entry per line). The ID is extracted from each entry the
    same way the GUI URL list does it, the video metadata is read from Twitch,
    and the chat is downloaded as a plain .json file named with the GUI's chat
    filename template (date, channel, id and title).

    Every download uses these settings, matching the GUI options:
      - format:            .json
      - compression:       none
      - trim:              none
      - embed images:      true  (-E)
      - third party emotes: BTTV, FFZ, 7TV and Giphy all enabled

    Chat files are written to F:\mergedTwitchVods, or to the folder you enter
    when that folder is missing (or to -OutputFolder when supplied).

.PARAMETER Inputs
    URLs, IDs, VOD file paths, or .txt list files. When omitted the script
    prompts for one entry per line, or reads them from stdin when piped.

.PARAMETER CliPath
    Path to TwitchDownloaderCLI.exe. Defaults to the exe published next to this
    script, the TWITCHDOWNLOADER_CLI environment variable, or a local build.

.PARAMETER OutputFolder
    Folder the .json files are written to. Defaults to F:\mergedTwitchVods. If
    that folder does not exist and no -OutputFolder was supplied, you are asked
    for the output folder (or for permission to create the default). The folder
    must be writable by the context running this script: a sandboxed shell can
    only write inside its own workspace, so run the batch file from Explorer.

.PARAMETER Template
    Chat file name template using the GUI tokens: {title}, {id}, {channel},
    {channel_id}, {date}, {random_string}, {trim_start}, {trim_end},
    {trim_length}, {length}, {views}, {game}, {clipper}, {clipper_id},
    {date_custom="..."}, {trim_start_custom="..."}, {trim_end_custom="..."},
    {trim_length_custom="..."} and {length_custom="..."}. Invalid file name
    characters are replaced with their full-width equivalents like the GUI.

.PARAMETER Threads
    Number of parallel chat download threads passed to the CLI (default 4).

.PARAMETER OnExists
    What to do when the chat file already exists: Skip (default), Overwrite,
    or Rename.

.PARAMETER TrimTitle
    Trim leading/trailing whitespace from the video title before building the
    file name. Off by default so names match the GUI exactly.

.PARAMETER DryRun
    Print the file names and CLI command without downloading anything.

.EXAMPLE
    .\DownloadChats.bat https://www.twitch.tv/videos/2924867318

.EXAMPLE
    .\DownloadChats.bat "F:\TwitchCompleted\vods\[2026-11-09]_Streamer_2924867318_vod.mp4"

.EXAMPLE
    .\DownloadChats.bat .\vods.txt -OutputFolder "F:\Chats" -Threads 8

.EXAMPLE
    .\DownloadChats.bat .\vods.txt -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0, ValueFromRemainingArguments = $true)]
    [string[]] $Inputs = @(),

    [string] $CliPath = '',

    [string] $OutputFolder = '',

    [string] $Template = '[{date_custom="yyyy-MM-dd"}]_{channel}_{id}_{title}_chat.json',

    [ValidateRange(1, 100)]
    [int] $Threads = 4,

    [ValidateSet('Skip', 'Overwrite', 'Rename')]
    [string] $OnExists = 'Skip',

    [switch] $TrimTitle,

    [switch] $DryRun,

    [string] $ResumeFile = ''
)

$ErrorActionPreference = 'Stop'

$script:Utf8 = [System.Text.UTF8Encoding]::new($false)
$script:BundleFailure = $false
$script:DefaultOutputFolder = 'F:\mergedTwitchVods'
$script:PauseAtEnd = $false
$script:InvalidFileNameChars = [System.IO.Path]::GetInvalidFileNameChars()
$script:FullWidthMap = @{
    '*' = [char]0xFF0A
    '"' = [char]0xFF02
    ':' = [char]0xFF1A
    '<' = [char]0xFF1C
    '>' = [char]0xFF1E
    '?' = [char]0xFF1F
    '|' = [char]0xFF5C
    '/' = [char]0xFF0F
    '\' = [char]0xFF3C
}

try { [Console]::OutputEncoding = $script:Utf8 } catch { }

function Write-Step {
    param([string] $Message)
    Write-Host $Message -ForegroundColor Cyan
}

function Write-Note {
    param([string] $Message)
    Write-Host $Message -ForegroundColor DarkGray
}

function Write-Fail {
    param([string] $Message)
    Write-Host $Message -ForegroundColor Red
}

function Exit-Script {
    param([int] $Code)

    if ($script:PauseAtEnd) {
        Write-Host ''
        [void](Read-Host 'Press Enter to close')
    }

    exit $Code
}

function Resolve-CliPath {
    param([string] $ExplicitPath)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (-not (Test-Path -LiteralPath $ExplicitPath -PathType Leaf)) {
            throw ("TwitchDownloaderCLI.exe was not found at '" + $ExplicitPath + "'.")
        }
        return (Resolve-Path -LiteralPath $ExplicitPath).ProviderPath
    }

    if (-not [string]::IsNullOrWhiteSpace($env:TWITCHDOWNLOADER_CLI)) {
        if (-not (Test-Path -LiteralPath $env:TWITCHDOWNLOADER_CLI -PathType Leaf)) {
            throw ("TWITCHDOWNLOADER_CLI points to a missing file: '" + $env:TWITCHDOWNLOADER_CLI + "'.")
        }
        return (Resolve-Path -LiteralPath $env:TWITCHDOWNLOADER_CLI).ProviderPath
    }

    $candidates = @(
        (Join-Path $PSScriptRoot 'TwitchDownloaderCLI.exe'),
        (Join-Path $PSScriptRoot '..\bin\Release\net10.0\publish\Windows\TwitchDownloaderCLI.exe'),
        (Join-Path $PSScriptRoot '..\bin\Debug\net10.0\TwitchDownloaderCLI.exe')
    )

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).ProviderPath
        }
    }

    throw 'Could not find TwitchDownloaderCLI.exe. Publish the CLI or pass -CliPath.'
}

function ConvertTo-FullPath {
    param([string] $Path)

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }

    return [System.IO.Path]::GetFullPath((Join-Path (Get-Location).ProviderPath $Path))
}

function Test-LowIntegrity {
    try {
        $groups = & whoami.exe /groups 2>$null
        return [bool]($groups -match 'S-1-16-4096')
    }
    catch {
        return $false
    }
}

function Test-FolderWritable {
    param([string] $Directory)

    $probe = Join-Path $Directory ('.td-write-test-' + [guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [System.IO.File]::WriteAllText($probe, 'probe')
        Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
        return $true
    }
    catch {
        try { Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue } catch { }
        return $false
    }
}

function Test-IsElevated {
    try {
        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
        return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    catch {
        return $false
    }
}

function Start-ElevatedInstance {
    $payload = [pscustomobject]@{
        Inputs = @($Inputs)
        CliPath = $CliPath
        OutputFolder = $OutputFolder
        Template = $Template
        Threads = $Threads
        OnExists = $OnExists
        TrimTitle = [bool]$TrimTitle
        DryRun = [bool]$DryRun
        PauseAtEnd = (-not [Console]::IsInputRedirected)
    }

    $payloadPath = Join-Path ([System.IO.Path]::GetTempPath()) ('TwitchChatsElevate-' + [guid]::NewGuid().ToString('N') + '.json')

    try {
        $payload | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $payloadPath -Encoding UTF8
    }
    catch {
        Write-Fail ('  Could not write the elevation payload: ' + $_.Exception.Message)
        return $false
    }

    $hostExe = $null
    try {
        $hostExe = (Get-Process -Id $PID).Path
    }
    catch { }

    if ([string]::IsNullOrWhiteSpace($hostExe)) {
        $hostExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    }

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $hostExe
    $startInfo.Arguments = '-NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '" -ResumeFile "' + $payloadPath + '"'
    $startInfo.WorkingDirectory = (Get-Location).ProviderPath
    $startInfo.UseShellExecute = $true
    $startInfo.Verb = 'runas'

    try {
        [void][System.Diagnostics.Process]::Start($startInfo)
        Write-Note 'The output folder requires administrator rights.'
        Write-Note 'Continuing in an elevated window; approve the UAC prompt.'
        return $true
    }
    catch {
        Remove-Item -LiteralPath $payloadPath -Force -ErrorAction SilentlyContinue
        return $false
    }
}

function Write-OutputFolderHelp {
    param([string] $Directory)

    Write-Fail ('[ERROR] Cannot write to the output folder: ' + $Directory)
    Write-Note ('  Running as: ' + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)

    if (Test-LowIntegrity) {
        Write-Note '  This shell is running with low integrity (sandboxed), so it can only write inside its workspace.'
        Write-Note '  Close it and run DownloadChats.bat by double-clicking it in Windows Explorer,'
        Write-Note '  or choose a folder inside the workspace (for example F:\TwitchVods).'
    }
    else {
        Write-Note '  Choose a folder you can write to, or fix the folder permissions.'
    }
}

function Resolve-OutputDirectory {
    param([string] $Requested, [switch] $NoCreate)

    $directory = $null

    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        $directory = ConvertTo-FullPath -Path $Requested
        if (Test-Path -LiteralPath $directory -PathType Leaf) {
            throw ('The output folder path is a file: ' + $directory)
        }
    }
    else {
        $default = ConvertTo-FullPath -Path $script:DefaultOutputFolder

        if (Test-Path -LiteralPath $default -PathType Container) {
            $directory = $default
        }
        elseif ($NoCreate) {
            return $default
        }
        elseif ([Console]::IsInputRedirected) {
            New-Item -ItemType Directory -Path $default -Force | Out-Null
            Write-Note ('Output folder did not exist and was created: ' + $default)
            $directory = $default
        }
        else {
            Write-Host ''
            Write-Step ('Output folder not found: ' + $default)
            $answer = Read-Host 'Enter the output folder (leave empty to create the default)'
            if ([string]::IsNullOrWhiteSpace($answer)) {
                $answer = $default
            }
            else {
                $answer = $answer.Trim().Trim('"')
            }
            $directory = ConvertTo-FullPath -Path $answer
        }
    }

    if ($NoCreate) {
        return $directory
    }

    while ($true) {
        if ($directory -and (Test-Path -LiteralPath $directory -PathType Leaf)) {
            Write-Fail ('[ERROR] That path is a file: ' + $directory)
        }
        elseif ($directory -and -not (Test-Path -LiteralPath $directory -PathType Container)) {
            try {
                New-Item -ItemType Directory -Path $directory -Force | Out-Null
                Write-Note ('Created output folder: ' + $directory)
            }
            catch {
                Write-Fail ('[ERROR] Could not create the output folder: ' + $_.Exception.Message)
                $directory = $null
            }
        }

        if ($directory -and (Test-FolderWritable -Directory $directory)) {
            return $directory
        }

        if ($directory -and -not (Test-IsElevated)) {
            # The folder is protected (high integrity label) and needs elevation.
            throw 'ELEVATION_REQUIRED'
        }

        if ($directory) {
            Write-Host ''
            Write-OutputFolderHelp -Directory $directory
        }

        if ([Console]::IsInputRedirected) {
            throw ('The output folder is not writable: ' + $directory)
        }

        Write-Host ''
        $answer = Read-Host 'Enter another output folder (leave empty to abort)'
        if ([string]::IsNullOrWhiteSpace($answer)) {
            throw 'No writable output folder was provided.'
        }

        $directory = ConvertTo-FullPath -Path $answer.Trim().Trim('"')
    }
}

function ConvertTo-SafeName {
    param([string] $Name)

    if ([string]::IsNullOrEmpty($Name)) {
        return $Name
    }

    $name = [regex]::Replace($Name, '(?<=\d):(?=\d\d)', '_')
    $builder = [System.Text.StringBuilder]::new($name.Length + 8)

    foreach ($character in $name.ToCharArray()) {
        $text = [string]$character

        if ($script:FullWidthMap.ContainsKey($text)) {
            [void]$builder.Append($script:FullWidthMap[$text])
        }
        elseif ([array]::IndexOf($script:InvalidFileNameChars, $character) -ge 0) {
            [void]$builder.Append('_')
        }
        else {
            [void]$builder.Append($character)
        }
    }

    return $builder.ToString()
}

function ConvertTo-LocalDateTime {
    param($Value)

    if ($null -eq $Value) {
        return (Get-Date)
    }

    if ($Value -is [datetime]) {
        return $Value.ToLocalTime()
    }

    if ($Value -is [datetimeoffset]) {
        return $Value.LocalDateTime
    }

    $text = [string]$Value
    $offset = [datetimeoffset]::MinValue
    if ([datetimeoffset]::TryParse($text, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None, [ref]$offset)) {
        return $offset.LocalDateTime
    }

    $parsed = [datetime]::MinValue
    if ([datetime]::TryParse($text, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsed)) {
        return $parsed.ToLocalTime()
    }

    return (Get-Date)
}

function Format-Duration {
    param([timespan] $Value, [string] $Format = 'HH\-mm\-ss')

    # The GUI's formatter treats "HH" as total hours instead of a 24 hour clock.
    if ($Format -eq 'HH\-mm\-ss') {
        $hours = [int][math]::Floor($Value.TotalHours)
        return ('{0:00}-{1:00}-{2:00}' -f $hours, $Value.Minutes, $Value.Seconds)
    }

    try {
        return $Value.ToString($Format)
    }
    catch {
        return $Value.ToString('hh\-mm\-ss')
    }
}

function Expand-DateToken {
    param([string] $Text, [datetime] $Value)

    $regex = [regex]::new('\{date_custom="(.*?)"\}')

    while ($true) {
        $match = $regex.Match($Text)
        if (-not $match.Success) {
            break
        }

        try {
            $formatted = $Value.ToString($match.Groups[1].Value)
        }
        catch {
            $formatted = $Value.ToString('M-d-yy')
        }

        $formatted = ConvertTo-SafeName $formatted
        $Text = $Text.Substring(0, $match.Index) + $formatted + $Text.Substring($match.Index + $match.Length)
    }

    return $Text
}

function Expand-DurationToken {
    param([string] $Text, [string] $Pattern, [timespan] $Value)

    $regex = [regex]::new($Pattern)

    while ($true) {
        $match = $regex.Match($Text)
        if (-not $match.Success) {
            break
        }

        $formatted = ConvertTo-SafeName (Format-Duration -Value $Value -Format $match.Groups[1].Value)
        $Text = $Text.Substring(0, $match.Index) + $formatted + $Text.Substring($match.Index + $match.Length)
    }

    return $Text
}

function Expand-ChatTemplate {
    param([string] $TemplateText, $Target, [switch] $TrimTitle)

    $date = ConvertTo-LocalDateTime $Target.CreatedAt
    $titleText = [string]$Target.Title
    if ($TrimTitle) {
        $titleText = $titleText.Trim()
    }

    $id = ConvertTo-SafeName ([string]$Target.Id)
    $title = ConvertTo-SafeName $titleText
    $channel = ConvertTo-SafeName ([string]$Target.Channel)
    $channelId = ConvertTo-SafeName ([string]$Target.ChannelId)
    $game = ConvertTo-SafeName ([string]$Target.Game)
    $clipper = ConvertTo-SafeName ([string]$Target.Clipper)
    $clipperId = ConvertTo-SafeName ([string]$Target.ClipperId)

    $length = $Target.Length
    if ($null -eq $length) {
        $length = [timespan]::Zero
    }

    $trimStart = [timespan]::Zero
    $trimEnd = $length
    $trimLength = $length

    $name = $TemplateText
    $name = $name.Replace('{title}', $title)
    $name = $name.Replace('{id}', $id)
    $name = $name.Replace('{channel_id}', $channelId)
    $name = $name.Replace('{channel}', $channel)
    $name = $name.Replace('{clipper_id}', $clipperId)
    $name = $name.Replace('{clipper}', $clipper)
    $name = $name.Replace('{date}', $date.ToString('M-d-yy'))
    $name = $name.Replace('{random_string}', ([System.IO.Path]::GetRandomFileName() -replace '\.', ''))
    $name = $name.Replace('{trim_start}', (Format-Duration -Value $trimStart))
    $name = $name.Replace('{trim_end}', (Format-Duration -Value $trimEnd))
    $name = $name.Replace('{trim_length}', (Format-Duration -Value $trimLength))
    $name = $name.Replace('{length}', (Format-Duration -Value $length))
    $name = $name.Replace('{views}', ([string]$Target.Views))
    $name = $name.Replace('{game}', $game)

    $name = Expand-DateToken -Text $name -Value $date
    $name = Expand-DurationToken -Text $name -Pattern '\{trim_start_custom="(.*?)"\}' -Value $trimStart
    $name = Expand-DurationToken -Text $name -Pattern '\{trim_end_custom="(.*?)"\}' -Value $trimEnd
    $name = Expand-DurationToken -Text $name -Pattern '\{trim_length_custom="(.*?)"\}' -Value $trimLength
    $name = Expand-DurationToken -Text $name -Pattern '\{length_custom="(.*?)"\}' -Value $length

    # Windows silently strips trailing dots and spaces, so do it here as well so
    # the collision check and the CLI agree on the final name.
    $name = $name.TrimEnd(' ', '.')
    return (ConvertTo-SafeName $name)
}

function Find-VideoReference {
    param([string] $Text)

    if ([string]::IsNullOrWhiteSpace($Text)) {
        return $null
    }

    $value = $Text.Trim().Trim('"').Trim()

    if ($value -match '(?i)twitch\.tv/videos/(\d+)') {
        return [pscustomobject]@{ Kind = 'vod'; Id = $Matches[1] }
    }

    if ($value -match '(?i)twitch\.tv/[^/\s]+/video/(\d+)') {
        return [pscustomobject]@{ Kind = 'vod'; Id = $Matches[1] }
    }

    if ($value -match '(?i)twitch\.tv/[^/\s]+/v/(\d+)') {
        return [pscustomobject]@{ Kind = 'vod'; Id = $Matches[1] }
    }

    if ($value -match '(?i)clips\.twitch\.tv/([A-Za-z0-9_-]+)') {
        return [pscustomobject]@{ Kind = 'clip'; Id = $Matches[1] }
    }

    if ($value -match '(?i)twitch\.tv/[^/\s]+/clip/([A-Za-z0-9_-]+)') {
        return [pscustomobject]@{ Kind = 'clip'; Id = $Matches[1] }
    }

    if ($value -match '^(\d{6,12})$') {
        return [pscustomobject]@{ Kind = 'vod'; Id = $Matches[1] }
    }

    # VOD file names such as [2026-11-09]_Streamer_2924867318_title_vod.mp4
    $fileName = [System.IO.Path]::GetFileNameWithoutExtension($value)
    foreach ($token in ($fileName -split '_')) {
        $candidate = $token.Trim()
        if ($candidate -match '^\d{6,12}$' -and -not (Test-LooksLikeDate -Token $candidate)) {
            return [pscustomobject]@{ Kind = 'vod'; Id = $candidate }
        }
    }

    $match = [regex]::Match($value, '(?<!\d)(\d{6,12})(?!\d)')
    if ($match.Success -and -not (Test-LooksLikeDate -Token $match.Value)) {
        return [pscustomobject]@{ Kind = 'vod'; Id = $match.Value }
    }

    return $null
}

function Test-LooksLikeDate {
    param([string] $Token)

    if ($Token.Length -ne 8) {
        return $false
    }

    $year = [int]$Token.Substring(0, 4)
    $month = [int]$Token.Substring(4, 2)
    $day = [int]$Token.Substring(6, 2)

    return ($year -ge 2000 -and $year -le 2100 -and $month -ge 1 -and $month -le 12 -and $day -ge 1 -and $day -le 31)
}

function Invoke-InfoText {
    param([string] $Id, [int] $Attempt = 1)

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $script:CliExe
    $startInfo.Arguments = 'info --id ' + $Id + ' --format raw --log-level None'
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = $script:Utf8
    $startInfo.StandardErrorEncoding = $script:Utf8

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    [void]$process.Start()

    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()

    if (-not $process.WaitForExit(180000)) {
        try { $process.Kill() } catch { }
        Write-Fail '  Timed out while loading the Twitch metadata.'
        return $null
    }

    $stdout = $stdoutTask.Result
    $stderr = $stderrTask.Result

    if ($process.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($stdout)) {
        $errorLines = @($stderr -split "`r?`n" | Where-Object { $_.Trim().Length -gt 0 } | ForEach-Object { $_.Trim() })

        # The single-file host unpacks its native libraries on first use. AV
        # scanners can lock those files during the final rename, so retry the
        # process a couple of times before giving up.
        if ($errorLines -match '^Failure processing application bundle\.') {
            if ($Attempt -lt 3 -and -not $script:BundleFailure) {
                Write-Note ('  TwitchDownloaderCLI could not unpack its bundled files. Retrying in 2 seconds (attempt ' + ($Attempt + 1) + '/3)...')
                Start-Sleep -Seconds 2
                return (Invoke-InfoText -Id $Id -Attempt ($Attempt + 1))
            }

            if (-not $script:BundleFailure) {
                Write-Fail '  TwitchDownloaderCLI could not unpack its bundled native libraries.'
                Write-Note '  This build of the CLI embeds libSkiaSharp.dll and libHarfBuzzSharp.dll and has to unpack them on first run.'
                Write-Note '  Republish it with the Windows profile so those DLLs sit next to the exe, or delete this folder and retry:'

                $extractBase = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
                if ([string]::IsNullOrWhiteSpace($extractBase)) {
                    $extractBase = Join-Path $env:TEMP '.net'
                }
                Write-Note ('    ' + (Join-Path $extractBase 'TwitchDownloaderCLI'))
                $script:BundleFailure = $true
            }
        }

        foreach ($line in ($errorLines | Select-Object -First 6)) {
            Write-Fail ('  ' + $line)
        }
        return $null
    }

    return $stdout
}

function Get-ChatTarget {
    param([string] $Kind, [string] $Id)

    $text = Invoke-InfoText -Id $Id
    if ([string]::IsNullOrWhiteSpace($text)) {
        return $null
    }

    $line = ($text -split "`r?`n" | Where-Object { $_.Trim().Length -gt 0 } | Select-Object -First 1)
    if (-not $line) {
        return $null
    }

    try {
        $json = $line | ConvertFrom-Json
    }
    catch {
        return $null
    }

    if ($Kind -eq 'clip') {
        $clip = $json.data.clip
        if ($null -eq $clip) {
            return $null
        }

        $channel = $null
        $channelId = $null
        if ($clip.broadcaster) {
            $channel = $clip.broadcaster.displayName
            if ([string]::IsNullOrWhiteSpace($channel)) {
                $channel = $clip.broadcaster.login
            }
            $channelId = $clip.broadcaster.id
        }

        $clipper = $null
        $clipperId = $null
        if ($clip.curator) {
            $clipper = $clip.curator.displayName
            $clipperId = $clip.curator.id
        }

        $game = $null
        if ($clip.game) {
            $game = $clip.game.displayName
        }

        return [pscustomobject]@{
            Kind = 'clip'
            Id = $Id
            Title = $clip.title
            Channel = $channel
            ChannelId = $channelId
            CreatedAt = $clip.createdAt
            Length = [timespan]::FromSeconds([double]$clip.durationSeconds)
            Views = $clip.viewCount
            Game = $game
            Clipper = $clipper
            ClipperId = $clipperId
        }
    }

    $video = $json.data.video
    if ($null -eq $video) {
        return $null
    }

    $channel = $null
    $channelId = $null
    if ($video.owner) {
        $channel = $video.owner.displayName
        if ([string]::IsNullOrWhiteSpace($channel)) {
            $channel = $video.owner.login
        }
        $channelId = $video.owner.id
    }

    $game = $null
    if ($video.game) {
        $game = $video.game.displayName
    }

    return [pscustomobject]@{
        Kind = 'vod'
        Id = $Id
        Title = $video.title
        Channel = $channel
        ChannelId = $channelId
        CreatedAt = $video.createdAt
        Length = [timespan]::FromSeconds([double]$video.lengthSeconds)
        Views = $video.viewCount
        Game = $game
        Clipper = $null
        ClipperId = $null
    }
}

if (-not [string]::IsNullOrWhiteSpace($ResumeFile)) {
    try {
        $payload = Get-Content -LiteralPath $ResumeFile -Raw | ConvertFrom-Json
        $Inputs = @($payload.Inputs | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_ })
        $CliPath = [string]$payload.CliPath
        $OutputFolder = [string]$payload.OutputFolder
        $Template = [string]$payload.Template
        $Threads = [int]$payload.Threads
        $OnExists = [string]$payload.OnExists
        $TrimTitle = [bool]$payload.TrimTitle
        $DryRun = [bool]$payload.DryRun
        $script:PauseAtEnd = [bool]$payload.PauseAtEnd
        Remove-Item -LiteralPath $ResumeFile -Force -ErrorAction SilentlyContinue
    }
    catch {
        Write-Fail ('[ERROR] Could not read the elevation payload: ' + $_.Exception.Message)
        Exit-Script 1
    }
}

try {
    $script:CliExe = Resolve-CliPath -ExplicitPath $CliPath
}
catch {
    Write-Fail ('[ERROR] ' + $_.Exception.Message)
    Exit-Script 1
}

$entries = New-Object System.Collections.Generic.List[string]
foreach ($inputValue in $Inputs) {
    if (-not [string]::IsNullOrWhiteSpace($inputValue)) {
        $entries.Add($inputValue.Trim())
    }
}

if ($entries.Count -eq 0 -and [Console]::IsInputRedirected) {
    while ($null -ne ($line = [Console]::In.ReadLine())) {
        if (-not [string]::IsNullOrWhiteSpace($line)) {
            $entries.Add($line.Trim())
        }
    }
}

if ($entries.Count -eq 0) {
    Write-Host ''
    Write-Step 'Enter Twitch VOD/clip URLs, VOD IDs, VOD file paths, or .txt list files.'
    Write-Note 'One entry per line. Press Enter on an empty line to start.'

    while ($true) {
        $line = Read-Host
        if ([string]::IsNullOrWhiteSpace($line)) {
            break
        }
        $entries.Add($line.Trim())
    }
}

$rawEntries = New-Object System.Collections.Generic.List[string]
foreach ($entry in $entries) {
    $isListFile = $false

    if (Test-Path -LiteralPath $entry -PathType Leaf) {
        $extension = [System.IO.Path]::GetExtension($entry)
        if ([string]::Equals($extension, '.txt', [System.StringComparison]::OrdinalIgnoreCase)) {
            $isListFile = $true
            try {
                foreach ($listLine in (Get-Content -LiteralPath $entry)) {
                    if (-not [string]::IsNullOrWhiteSpace($listLine)) {
                        $rawEntries.Add($listLine.Trim())
                    }
                }
            }
            catch {
                Write-Fail ('[ERROR] Could not read list file ''' + $entry + ''': ' + $_.Exception.Message)
            }
        }
    }

    if (-not $isListFile) {
        $rawEntries.Add($entry)
    }
}

try {
    $outputDirectory = Resolve-OutputDirectory -Requested $OutputFolder -NoCreate:$DryRun
}
catch {
    if ($_.Exception.Message -eq 'ELEVATION_REQUIRED') {
        if (Start-ElevatedInstance) {
            Exit-Script 3
        }

        Write-Fail '[ERROR] Administrator rights are required to write to the output folder.'
        Write-Note '  Right-click DownloadChats.bat and choose "Run as administrator".'
        if (Test-LowIntegrity) {
            Write-Note '  This shell is sandboxed; open the folder in Windows Explorer and run it there.'
        }
        Exit-Script 1
    }

    Write-Fail ('[ERROR] ' + $_.Exception.Message)
    Exit-Script 1
}

$items = New-Object System.Collections.Generic.List[object]
$seen = @{}
$invalid = 0

foreach ($entry in $rawEntries) {
    $reference = Find-VideoReference -Text $entry
    if ($null -eq $reference) {
        Write-Fail ('[invalid] No VOD or clip ID found in: ' + $entry)
        $invalid++
        continue
    }

    $key = $reference.Kind + '|' + $reference.Id
    if ($seen.ContainsKey($key)) {
        Write-Note ('[duplicate] ' + $entry)
        continue
    }

    $seen[$key] = $true
    $items.Add($reference)
}

if ($items.Count -eq 0) {
    Write-Host ''
    Write-Fail 'Nothing to do. No valid VOD or clip entries were supplied.'
    Exit-Script 1
}

Write-Host ''
Write-Step ('TwitchDownloaderCLI: ' + $script:CliExe)
Write-Note ('Template: ' + $Template)
Write-Note ('Output folder: ' + $outputDirectory)
Write-Note ('Entries: ' + $items.Count + '    Threads: ' + $Threads + '    On exists: ' + $OnExists)
if ($DryRun) {
    Write-Note 'Dry run: no chat files will be downloaded.'
}
if ($invalid -gt 0) {
    Write-Note ('Skipped invalid entries: ' + $invalid)
}

$index = 0
$downloaded = 0
$skipped = 0
$planned = 0
$failed = 0

foreach ($reference in $items) {
    $index++

    Write-Host ''
    Write-Step ('[' + $index + '/' + $items.Count + '] ' + $reference.Kind.ToUpperInvariant() + ' ' + $reference.Id)

    try {
        $target = Get-ChatTarget -Kind $reference.Kind -Id $reference.Id
        if ($null -eq $target) {
            Write-Fail '  Could not load the Twitch metadata for this entry.'
            $failed++
            continue
        }

        $fileName = Expand-ChatTemplate -TemplateText $Template -Target $target -TrimTitle:$TrimTitle
        $extension = [System.IO.Path]::GetExtension($fileName).ToLowerInvariant()
        if ($extension -ne '.json' -and $extension -ne '.html' -and $extension -ne '.txt') {
            Write-Fail ('  The template did not produce a .json, .html or .txt file name: ' + $fileName)
            $failed++
            continue
        }

        $outputPath = Join-Path $outputDirectory $fileName

        if ($OnExists -eq 'Skip' -and (Test-Path -LiteralPath $outputPath)) {
            Write-Note ('  Already exists, skipping: ' + $outputPath)
            $skipped++
            continue
        }

        Write-Host ('  -> ' + $outputPath)

        if ($DryRun) {
            Write-Note ('  [dry run] chatdownload -u ' + $reference.Id + ' -o <above> --compression None -E --bttv=true --ffz=true --stv=true --giphy=true -t ' + $Threads)
            $planned++
            continue
        }

        $collision = switch ($OnExists) {
            'Overwrite' { 'Overwrite' }
            'Rename' { 'Rename' }
            default { 'Exit' }
        }

        $cliArguments = @(
            'chatdownload'
            '-u', $reference.Id
            '-o', $outputPath
            '--compression', 'None'
            '-E'
            '--bttv=true'
            '--ffz=true'
            '--stv=true'
            '--giphy=true'
            '-t', [string]$Threads
            '--collision', $collision
        )

        & $script:CliExe @cliArguments
        $exitCode = $LASTEXITCODE

        if ($exitCode -ne 0) {
            Write-Fail ('  TwitchDownloaderCLI exited with code ' + $exitCode + '.')
            $failed++
            continue
        }

        if (-not (Test-Path -LiteralPath $outputPath -PathType Leaf)) {
            Write-Fail '  TwitchDownloaderCLI reported success but no chat file was created.'
            $failed++
            continue
        }

        $size = (Get-Item -LiteralPath $outputPath).Length
        Write-Note ('  Done (' + $size.ToString('N0') + ' bytes).')
        $downloaded++
    }
    catch {
        Write-Fail ('  ' + $_.Exception.Message)
        $failed++
    }
}

Write-Host ''
if ($DryRun) {
    Write-Step ('Dry run complete. File names resolved: ' + $planned + '    Existing: ' + $skipped + '    Failed: ' + $failed)
}
else {
    Write-Step ('Finished. Downloaded: ' + $downloaded + '    Skipped: ' + $skipped + '    Failed: ' + $failed)
}

if ($failed -gt 0) {
    Exit-Script 1
}

Exit-Script 0
