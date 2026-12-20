param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
if (Get-Process ImeDicSync -ErrorAction SilentlyContinue) { throw '既存プロセスがあるため中止します。' }
$exe = (Resolve-Path $Executable).Path
$version = (Get-Content "$PSScriptRoot/../tool.json" -Raw | ConvertFrom-Json).version
$state = Join-Path $PSScriptRoot "../dev/history/v$version/logs/ipc-$([guid]::NewGuid().ToString('N'))/state"
$environment = @{IMESYNC_STATE_DIRECTORY=[IO.Path]::GetFullPath($state)}
$pipeName = "KotorinToys.$([Security.Principal.WindowsIdentity]::GetCurrent().User.Value).ime-dic-sync"
function Send-ManagementRequest([string]$Command, [int]$Expected = $app.Id) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, 'InOut', [IO.Pipes.PipeOptions]::CurrentUserOnly)
    try {
        $pipe.Connect(6000)
        $writer = [IO.StreamWriter]::new($pipe)
        $id = [guid]::NewGuid().ToString('N')
        $writer.WriteLine((@{command=$Command;expectedPid=$Expected;requestId=$id} | ConvertTo-Json -Compress))
        $writer.Flush()
        $line = [IO.StreamReader]::new($pipe).ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult()
        $result = $line | ConvertFrom-Json
        if ($result.pid -ne $app.Id -or $result.requestId -ne $id -or $result.protocolVersion -ne 2 -or
            !$result.ready -or $result.version -ne $version -or $result.launchOrigin -ne $origin) { throw '管理応答の識別が不一致です。' }
        return $result.result
    } finally { $pipe.Dispose() }
}
function Wait-MainWindow {
    for ($i=0; $i -lt 60; $i++) {
        $app.Refresh()
        if ($app.MainWindowTitle -eq "辞書管理 - ImeDicSync - v$version") {
            return [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        }
        Start-Sleep -Milliseconds 150
    }
    throw '辞書管理画面を確認できません。'
}
function Find-Element($Window, $Id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    return $Window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
foreach ($origin in 'host_manual','standalone') {
    $launch = @{ FilePath=$exe; PassThru=$true; Environment=$environment }
    if ($origin -eq 'host_manual') { $launch.ArgumentList = '--startup','--launch-origin',$origin }
    $app = Start-Process @launch
    try {
        if ((Send-ManagementRequest status) -ne 'completed') { throw '状態取得失敗' }
        Start-Sleep -Milliseconds 800
        $app.Refresh()
        if ($origin -eq 'host_manual') {
            if ($app.MainWindowHandle -ne 0) { throw '管理起動で画面が開きました。' }
            if ((Send-ManagementRequest stop 1) -ne 'refused') { throw '別PIDの停止要求を拒否しませんでした。' }
            if ((Send-ManagementRequest show) -ne 'completed') { throw '再表示失敗' }
        }
        $window = Wait-MainWindow
        $second = Start-Process -FilePath $exe -Environment $environment -PassThru
        if (!$second.WaitForExit(5000) -or (Send-ManagementRequest status) -ne 'completed') { throw '二重起動時のPIDが不正です。' }
        $inputBox = Find-Element $window 'ReadingInput'
        if ($inputBox.Current.IsEnabled) {
            $value = $inputBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            try {
                $value.SetValue('かりにゅうりょく')
                if ((Send-ManagementRequest stop) -ne 'refused') { throw '入力中に停止しました。' }
                Write-Output '入力中の停止拒否を確認'
            } finally { $value.SetValue('') }
        }
        $button = Find-Element $window 'OpenAppSettings'
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 1800
        $dialog = $window.FindFirst(
            [System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,"設定 - ImeDicSync - v$version"))
        if (!$dialog -or $dialog.Current.ProcessId -ne $app.Id) { throw '設定画面の表示失敗' }
        try {
            $apply = $dialog.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,'適用'))
            if (!$apply -or $apply.Current.IsOffscreen) { throw '自動起動の適用が見つかりません。' }
            if ((Send-ManagementRequest stop) -ne 'refused') { throw '設定中に停止しました。' }
        } finally { $dialog.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() }
        Start-Sleep -Milliseconds 350
        if ((Send-ManagementRequest stop) -ne 'accepted' -or !$app.WaitForExit(6000) -or $app.ExitCode) { throw '正常停止失敗' }
        Write-Output "$origin 起動・表示・同一PID・設定中の終了拒否・正常終了を確認"
    } finally {
        if (!$app.HasExited) { Send-ManagementRequest stop | Out-Null }
        $app.Dispose()
    }
}
