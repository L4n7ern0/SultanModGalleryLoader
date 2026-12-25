param(
    [string]$RepoName = "SultanModGalleryLoader",
    [string]$RemoteUrl = "",
    [string]$Branch = "main",
    [string]$CommitMessage = "init",
    [ValidateSet("public", "private")]
    [string]$Visibility = "public"
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    if (-not (Test-Path (Join-Path $repoRoot ".git"))) {
        git init -b $Branch
    }

    # Squash entire repository history into a single clean initial commit
    $orphanBranch = "__init_reset_tmp__"
    git checkout --orphan $orphanBranch
    git add -A
    git commit -m $CommitMessage
    git branch -M $Branch
    git tag -f v1.0.0

    # Safely check whether 'origin' already exists (PS 5.1 throws on native stderr under Stop)
    $remotes = @(git remote)
    $hasOrigin = $remotes -contains "origin"

    if (-not [string]::IsNullOrWhiteSpace($RemoteUrl)) {
        if (-not $hasOrigin) {
            git remote add origin $RemoteUrl
        } else {
            git remote set-url origin $RemoteUrl
        }
    } elseif (-not $hasOrigin) {
        $ghCmd = Get-Command gh -ErrorAction SilentlyContinue
        if (-not $ghCmd) {
            throw "GitHub CLI (gh) not found. Please pass -RemoteUrl <git_url> or install gh."
        }

        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $repoUrl = (gh repo view $RepoName --json url --jq .url 2>$null)
        $viewExit = $LASTEXITCODE
        $ErrorActionPreference = $prevEap

        if ($viewExit -ne 0 -or [string]::IsNullOrWhiteSpace($repoUrl)) {
            Write-Host "Creating GitHub repository $RepoName ($Visibility)..."
            gh repo create $RepoName "--$Visibility" --source . --remote origin --description "BepInEx 6 IL2CPP gallery loader, dual portrait display mode, and vanilla comparison plugin for Sultan's Game"
        } else {
            git remote add origin "$($repoUrl.Trim()).git"
        }
    }

    git push -f -u origin $Branch
    git push -f origin v1.0.0
    Write-Host "Force-pushed clean initial commit and tag v1.0.0 to origin ($Branch)."
}
finally {
    Pop-Location
}
