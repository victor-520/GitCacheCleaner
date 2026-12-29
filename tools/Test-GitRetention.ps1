#requires -Version 7.2
# P0-04. Run as a standalone script. No repository argument is accepted.
param([string]$GitExe = 'D:\Install\Git\cmd\git.exe')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$git = (Get-Item -LiteralPath $GitExe).FullName
function Assert-LocalPath([string]$path) {
    if ($path -notmatch '^[A-Za-z]:\\') { throw "Not local: $path" }
    while ($path) {
        if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) { throw "Link: $path" }
        $path = [IO.Path]::GetDirectoryName($path)
    }
}
Assert-LocalPath $project
Assert-LocalPath $git
$root = Join-Path $project ('p004-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
Write-Output "Temporary fixture: $root"
$empty = (New-Item -ItemType Directory -Path "$root\empty").FullName
$settings = @{
    SystemRoot=$env:SystemRoot; WINDIR=$env:SystemRoot; ComSpec="$env:SystemRoot\System32\cmd.exe"
    PATH="$(Split-Path $git);$env:SystemRoot\System32"; HOME=$root; USERPROFILE=$root
    TEMP=$root; TMP=$root; XDG_CONFIG_HOME=$root; GIT_CONFIG_NOSYSTEM='1'
    GIT_CONFIG_GLOBAL='NUL'; GIT_ATTR_NOSYSTEM='1'; GIT_TERMINAL_PROMPT='0'
    GIT_ALLOW_PROTOCOL=''; GIT_NO_LAZY_FETCH='1'; GIT_OPTIONAL_LOCKS='0'
    GIT_CEILING_DIRECTORIES=$root; GIT_AUTHOR_NAME='Fixture'; GIT_COMMITTER_NAME='Fixture'
    GIT_AUTHOR_EMAIL='test@example.invalid'; GIT_COMMITTER_EMAIL='test@example.invalid'
    GIT_AUTHOR_DATE='2001-01-01T00:00:00Z'; GIT_COMMITTER_DATE='2001-01-01T00:00:00Z'
    GIT_CONFIG_COUNT='3'; GIT_CONFIG_KEY_0='core.hooksPath'; GIT_CONFIG_VALUE_0=$empty
    GIT_CONFIG_KEY_1='gc.auto'; GIT_CONFIG_VALUE_1='0'
    GIT_CONFIG_KEY_2='core.hideDotFiles'; GIT_CONFIG_VALUE_2='false'
}
function Invoke-FixtureGit([string]$dir, [string[]]$arguments, [string]$trace='') {
    if (!$dir.StartsWith("$root\")) { throw 'Outside fixture' }
    Assert-LocalPath $dir
    $psi = [Diagnostics.ProcessStartInfo]::new($git)
    $psi.WorkingDirectory = $dir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $psi.RedirectStandardError = $true
    $psi.Environment.Clear()
    foreach ($k in $settings.Keys) { $psi.Environment[$k]=$settings[$k] }
    if ($trace) { $psi.Environment['GIT_TRACE2_EVENT']=$trace }
    foreach ($arg in $arguments) { $psi.ArgumentList.Add($arg) }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $proc = [Diagnostics.Process]::Start($psi)
    try {
        $stdout = $proc.StandardOutput.ReadToEndAsync()
        $stderr = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        $timer.Stop()
        $out = $stdout.GetAwaiter().GetResult()
        $err = $stderr.GetAwaiter().GetResult()
        if ($proc.ExitCode -ne 0) { throw "$arguments exit=$($proc.ExitCode) $err $out" }
        if ($trace -or $arguments[0] -eq 'fsck') {
            Write-Host "$arguments exit=0 ms=$($timer.ElapsedMilliseconds) stderr=$err"
        }
        return $out.TrimEnd()
    } finally { $proc.Dispose() }
}
function Invoke-LocalGit { Invoke-FixtureGit $repo $args }
function Get-Digest([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function Get-FixtureSnapshot {
    $state = [ordered]@{
        refs = Invoke-LocalGit for-each-ref '--format=%(refname) %(objectname)'
        commits = Invoke-LocalGit rev-list --all --count
        stash = Invoke-LocalGit stash list '--format=%H'
        trees = Invoke-LocalGit worktree list --porcelain
        objects = Invoke-LocalGit cat-file --batch-all-objects '--batch-check=%(objectname) %(objecttype) %(objectsize)'
        config = Get-Digest "$repo\.git\config"
    }
    foreach ($path in @($repo,$linked)) {
        $key = Split-Path $path -Leaf
        $admin = Invoke-FixtureGit $path @('rev-parse','--absolute-git-dir')
        $state["$key.head"] = Invoke-FixtureGit $path @('rev-parse','HEAD')
        $state["$key.index"] = Get-Digest "$admin\index"
        $state["$key.entries"] = Invoke-FixtureGit $path @('ls-files','--stage')
        $state["$key.status"] = Invoke-FixtureGit $path @('status','--porcelain=v1','--untracked-files=all')
        $state["$key.log"] = Invoke-FixtureGit $path @('reflog','show','--format=%H %gs','HEAD')
        foreach ($file in Get-ChildItem -LiteralPath $path -File -Force) {
            $state["$key.file.$($file.Name)"] = Get-Digest $file.FullName
        }
    }
    foreach ($file in Get-ChildItem -LiteralPath "$repo\.git" -File -Recurse -Force | Where-Object FullName -Match '[\\/]logs[\\/]') {
        $state[$file.FullName.Substring($repo.Length)] = Get-Digest $file.FullName
    }
    return $state
}
function Compare-FixtureSnapshot($before,$after) {
    foreach ($key in (@($before.Keys)+@($after.Keys) | Sort-Object -Unique)) {
        if ($before[$key] -cne $after[$key]) { $key }
    }
}
$failed = $false
foreach ($mode in 'default','repository','pattern') {
    $repo = (New-Item -ItemType Directory -Path "$root\$mode").FullName
    $linked = "$root\$mode-linked"
    Write-Host "$mode $(Invoke-LocalGit --version)"
    $null = Invoke-LocalGit init -b main "--template=$empty"
    $rng = [Random]::new(1704)
    $same = [byte[]]::new(131072)
    $random = [byte[]]::new(131072)
    $rng.NextBytes($same)
    foreach ($i in 1..4) {
        $same[$i] = $i
        $rng.NextBytes($random)
        [IO.File]::WriteAllBytes("$repo\similar.bin",$same)
        [IO.File]::WriteAllBytes("$repo\random.bin",$random)
        $null = Invoke-LocalGit add -- similar.bin random.bin
        $null = Invoke-LocalGit commit -m "version-$i"
    }
    $null = Invoke-LocalGit switch --detach
    $null = Invoke-LocalGit commit --allow-empty -m 'reflog-only'
    $protected = Invoke-LocalGit rev-parse HEAD
    $null = Invoke-LocalGit switch main
    [IO.File]::AppendAllText("$repo\similar.bin",'stash')
    $null = Invoke-LocalGit stash push -m 'saved'
    $null = Invoke-LocalGit worktree add -b linked $linked 'HEAD~1'
    [IO.File]::WriteAllText("$linked\untracked.txt",'keep')
    [IO.File]::WriteAllText("$repo\staged.txt",'index')
    $null = Invoke-LocalGit add -- staged.txt
    [IO.File]::AppendAllText("$repo\staged.txt",'worktree')
    [IO.File]::WriteAllText("$root\orphan-$mode",'unreferenced fixture')
    $oid = Invoke-LocalGit hash-object -w -- "$root\orphan-$mode"
    $loose = "$repo\.git\objects\$($oid.Substring(0,2))\$($oid.Substring(2))"
    [IO.File]::SetLastWriteTimeUtc($loose,[datetime]'2001-01-01T00:00:00Z')
    if ($mode -ne 'default') {
        foreach ($key in 'gc.reflogExpire','gc.reflogExpireUnreachable','gc.worktreePruneExpire','gc.pruneExpire') {
            $null = Invoke-LocalGit config --local $key '1.day.ago'
        }
    }
    if ($mode -eq 'pattern') {
        $null = Invoke-LocalGit config --local 'gc.refs/heads/*.reflogExpire' '1.day.ago'
        $null = Invoke-LocalGit config --local 'gc.refs/heads/*.reflogExpireUnreachable' '1.day.ago'
    }
    $objects = [IO.Path]::GetFullPath((Invoke-LocalGit rev-parse --path-format=absolute --git-path objects))
    Assert-LocalPath $objects
    if ($objects -ne "$repo\.git\objects" -or (Test-Path "$objects\info\alternates")) { throw 'Unexpected object store' }
    $before = Get-FixtureSnapshot
    if (!$before.stash -or !$before["$mode.log"].Contains($protected) -or (Invoke-LocalGit rev-list --all).Contains($protected)) { throw 'Invalid recovery fixture' }
    $fsck = Invoke-LocalGit fsck --full
    if (!$fsck.Contains($oid)) { throw "Missing dangling blob: $fsck" }
    Write-Host "head=$($before["$mode.head"]) stash=$($before.stash) protected=$protected blob=$oid count=$(($before.objects -split '\n').Count)"
    $trace = "$root\$mode.trace"
    $null = Invoke-FixtureGit $repo @('-c','gc.reflogExpire=never','-c','gc.reflogExpireUnreachable=never','-c','gc.worktreePruneExpire=never','gc','--prune=never') $trace
    $after = Get-FixtureSnapshot
    $fsck = Invoke-LocalGit fsck --full
    $blobOk = (Invoke-LocalGit cat-file blob $oid) -ceq 'unreferenced fixture'
    $commitOk = (Invoke-LocalGit cat-file -t $protected) -eq 'commit'
    Start-Sleep -Seconds 2
    $later = Get-FixtureSnapshot
    $diff = @(Compare-FixtureSnapshot $before $after)
    $late = @(Compare-FixtureSnapshot $after $later)
    $events = Get-Content -LiteralPath $trace | ForEach-Object { ConvertFrom-Json -InputObject $_ }
    $starts = @($events | Where-Object event -eq child_start).Count
    $ends = @($events | Where-Object event -eq child_exit).Count
    $locks = @(Get-ChildItem "$repo\.git" -Recurse -Force -File | Where-Object Name -Match '(\.lock$|^gc\.pid$)').Count
    Write-Host "changes=[$diff] delayed=[$late] children=$starts/$ends locks=$locks blob=$blobOk commit=$commitOk fsck=$fsck"
    if ($late.Count -or $starts -ne $ends -or $locks -or !$blobOk -or !$commitOk -or !$fsck.Contains($oid)) { throw 'Retention or process check failed' }
    if ($diff.Count) { $failed=$true }
}
if ($failed) { throw 'Snapshot differences: block affected configurations' }
