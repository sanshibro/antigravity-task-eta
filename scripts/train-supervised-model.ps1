$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
& (Join-Path $repoRoot "scripts\install-global.ps1")

$col = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-collector.exe"
$brainDir = Join-Path $env:USERPROFILE ".gemini\antigravity\brain"
$pluginDataDir = Join-Path $env:USERPROFILE ".gemini\antigravity\plugin_data\task-eta"
$outReport = Join-Path $repoRoot "reports\supervised-cv-results.json"

Write-Host "Running 5-Fold Cross-Validation & EWMA-Anchored Supervised Bayesian Huber-Ridge Pre-Training..."
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$rawJson = & $col --train-history --brain-dir $brainDir --data-dir $pluginDataDir --out-report $outReport
$sw.Stop()

$rep = $rawJson | ConvertFrom-Json
$cv = $rep.cvSummary

Write-Host ("Completed in {0:N2}s across {1} real completed missions ({2} with structured update_steps)!" -f $sw.Elapsed.TotalSeconds, $cv.totalMissions, $cv.structuredStepsMissions)
Write-Host ""
Write-Host "=== 5-FOLD OUT-OF-FOLD CROSS-VALIDATION (APPLE-TO-APPLE BENCHMARK) ==="
Write-Host ("[Stage 1: t=0s Prompt-Start] Static Cold Priors (v0.1) : Log-RMSE={0} | MedAE={1}s | MAE={2}s | RatioAcc={3}% | Hit30%={4}%" -f `
    $cv.staticColdPriors.logRmse, $cv.staticColdPriors.medAeSec, $cv.staticColdPriors.maeSec, $cv.staticColdPriors.avgRatioAccuracyPct, $cv.staticColdPriors.within30PctHitRate)
Write-Host ("[Stage 1: t=0s Prompt-Start] 1D Bucket EWMA (v0.3)     : Log-RMSE={0} | MedAE={1}s | MAE={2}s | RatioAcc={3}% | Hit30%={4}%" -f `
    $cv.t0CausalEwma.logRmse, $cv.t0CausalEwma.medAeSec, $cv.t0CausalEwma.maeSec, $cv.t0CausalEwma.avgRatioAccuracyPct, $cv.t0CausalEwma.within30PctHitRate)
Write-Host ("[Stage 1: t=0s Prompt-Start] Supervised Ridge (v0.4)   : Log-RMSE={0} | MedAE={1}s | MAE={2}s | RatioAcc={3}% | Hit30%={4}%" -f `
    $cv.t0CausalSupervised.logRmse, $cv.t0CausalSupervised.medAeSec, $cv.t0CausalSupervised.maeSec, $cv.t0CausalSupervised.avgRatioAccuracyPct, $cv.t0CausalSupervised.within30PctHitRate)
Write-Host ""
Write-Host ("[Stage 2: Post-Plan/Tools]   1D Bucket+Step EWMA (v0.3): Log-RMSE={0} | MedAE={1}s | MAE={2}s | RatioAcc={3}% | Hit30%={4}%" -f `
    $cv.postPlanEwma.logRmse, $cv.postPlanEwma.medAeSec, $cv.postPlanEwma.maeSec, $cv.postPlanEwma.avgRatioAccuracyPct, $cv.postPlanEwma.within30PctHitRate)
Write-Host ("[Stage 2: Post-Plan/Tools]   Supervised Dual-ML (v0.4) : Log-RMSE={0} | MedAE={1}s | MAE={2}s | RatioAcc={3}% | Hit30%={4}%" -f `
    $cv.postPlanSupervised.logRmse, $cv.postPlanSupervised.medAeSec, $cv.postPlanSupervised.maeSec, $cv.postPlanSupervised.avgRatioAccuracyPct, $cv.postPlanSupervised.within30PctHitRate)
Write-Host ""
Write-Host ("[Subset: 96 Multi-Step Runs] Step-Sum EWMA (v0.3)      : Log-RMSE={0} | MedAE={1}s | MAE={2}s | RatioAcc={3}% | Hit30%={4}%" -f `
    $cv.structuredStepsEwma.logRmse, $cv.structuredStepsEwma.medAeSec, $cv.structuredStepsEwma.maeSec, $cv.structuredStepsEwma.avgRatioAccuracyPct, $cv.structuredStepsEwma.within30PctHitRate)
Write-Host ("[Subset: 96 Multi-Step Runs] Supervised Model B (v0.4) : Log-RMSE={0} | MedAE={1}s | MAE={2}s | RatioAcc={3}% | Hit30%={4}%" -f `
    $cv.structuredStepsSupervised.logRmse, $cv.structuredStepsSupervised.medAeSec, $cv.structuredStepsSupervised.maeSec, $cv.structuredStepsSupervised.avgRatioAccuracyPct, $cv.structuredStepsSupervised.within30PctHitRate)
Write-Host ""
Write-Host ("[Stage 3: Mid-Mission ({0} Live Checkpoints)] Softplus EWMA (v0.3) : Log-RMSE={1} | MedAE={2}s | MAE={3}s | RatioAcc={4}% | Hit30%={5}%" -f `
    $cv.midCheckpointsCount, $cv.midRemainingHeuristicSoftplus.logRmse, $cv.midRemainingHeuristicSoftplus.medAeSec, $cv.midRemainingHeuristicSoftplus.maeSec, $cv.midRemainingHeuristicSoftplus.avgRatioAccuracyPct, $cv.midRemainingHeuristicSoftplus.within30PctHitRate)
Write-Host ("[Stage 3: Mid-Mission ({0} Live Checkpoints)] Supervised Model C   : Log-RMSE={1} | MedAE={2}s | MAE={3}s | RatioAcc={4}% | Hit30%={5}%" -f `
    $cv.midCheckpointsCount, $cv.midRemainingSupervisedModelC.logRmse, $cv.midRemainingSupervisedModelC.medAeSec, $cv.midRemainingSupervisedModelC.maeSec, $cv.midRemainingSupervisedModelC.avgRatioAccuracyPct, $cv.midRemainingSupervisedModelC.within30PctHitRate)
