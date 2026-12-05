# Used by check-optimization-ui.ps1 in a fresh Test profile with both synthetic provider flags.
function Test-OfflinePanels {
    $null = Send-Action @{action='interactions';value='user-guide'} 'guide-wide'
    $null = Send-Action @{action='resize';width=680;height=700} 'narrow'
    $null = Send-Action @{action='interactions';value='user-guide'} 'guide-compact'
    $guideLog = Join-Path $control 'interaction-evidence.jsonl'
    $guides = @(Get-Content -LiteralPath $guideLog | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object action -eq 'user-guide')
    if ($guides.Count -ne 2 -or $guides[0].verified.compact -or !$guides[1].verified.compact) { throw 'Expected both help layouts' }
    $null = Send-Action @{action='resize';width=1150;height=780} 'restore-size'
    $null = Send-Action @{action='page';value='Library'} 'return-from-guide'
    Save-Identity
    $open = Send-Action @{action='playground';value='open'} 'chat-open'
    if ($open.visualScreen -ne 'Playground') { throw 'Wrong chat surface' }
    $chatLog = Join-Path $control 'playground-evidence.jsonl'
    $state = Get-Content -LiteralPath $chatLog -Tail 1 | ConvertFrom-Json
    if (!$state.synthetic -or $state.realApi -or $state.realCredentials -or $state.productionAccess) { throw 'Synthetic service evidence required' }
    $null = Send-Action @{action='playground';value='new';temporary=$true} 'chat-empty'
    $null = Send-Action @{action='playground';value='options';provider='ChatGPT'} 'chat-provider'
    $null = Send-Action @{action='playground';value='panels';left=$true;right=$true} 'chat-panels'

    function Find-Control([string]$Id) {
        $process.Refresh()
        $window = [Windows.Automation.AutomationElement]::FromHandle($script:verifiedWindow)
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$Id)
        $element = $window.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
        if ($element -and $element.Current.ProcessId -ne $process.Id) { throw "Unexpected UIA owner for $Id" }
        return $element
    }
    function Wait-Control([string]$Id) {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do {
            $element = Find-Control $Id
            if ($element -and $element.Current.IsEnabled) { return $element }
            Start-Sleep -Milliseconds 100
        } while ($clock.Elapsed.TotalSeconds -lt 12)
        throw "Missing or disabled $Id"
    }
    function Click-Control([string]$Id) {
        $element = Wait-Control $Id
        $invoke = $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
        $invoke.Invoke()
    }

    Click-Control 'PlaygroundConnectChatGpt'
    $first = (Wait-Control 'PlaygroundChatGptSignIn').Current.Name
    if ($first -ne 'Continue with ChatGPT' -or (Find-Control 'PlaygroundChatGptSignOut')) { throw 'Unexpected unconnected state' }
    # Rendering-only synthetic account implementation is selected by the same Test and Diagnostics
    # predicates as the Playground fixture plus THE_ORDER_NATIVE_CHATGPT_FIXTURE=1.
    if ($start.Environment['THE_ORDER_NATIVE_CHATGPT_FIXTURE'] -ne '1' -or $start.Environment['THE_ORDER_NATIVE_PLAYGROUND_FIXTURE'] -ne '1' -or
        $start.Environment['THE_ORDER_NATIVE_DIAGNOSTICS'] -ne '1' -or $start.Environment['THE_ORDER_NATIVE_PROFILE_KIND'] -ne 'Test') { throw 'Synthetic accounts are required' }
    Click-Control 'PlaygroundChatGptSignIn'
    $null = Wait-Control 'PlaygroundChatGptSignOut'
    $signedIn = (Wait-Control 'PlaygroundChatGptSignIn').Current.Name
    if ($first -eq $signedIn) { throw 'Connected label failed to update' }
    Click-Control 'PlaygroundChatGptAddAccount'
    Start-Sleep -Milliseconds 450
    $accountId = (Wait-Control 'PlaygroundChatGptAccounts').Current.AutomationId
    $null = Wait-Control 'PlaygroundChatGptSignOut'
    Click-Control 'PlaygroundChatGptSignOut'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (Find-Control 'PlaygroundChatGptSignOut') {
        if ($clock.Elapsed.TotalSeconds -ge 10) { throw 'Sign-out did not clear the connected account' }
        Start-Sleep -Milliseconds 100
    }
    $signedOut = (Wait-Control 'PlaygroundChatGptSignIn').Current.Name
    if ($signedOut -ne $first) { throw 'Sign-out did not restore the connection prompt' }
    Click-Control 'CloseButton'
    $null = Send-Action @{action='playground';value='history'} 'chat-history'
    $null = Send-Action @{action='playground';value='session-options'} 'chat-session-options'
    $null = Send-Action @{action='page';value='Settings'} 'settings-entry'
    if (Find-Control 'SettingsBack') { Click-Control 'SettingsBack' }
    Click-Control 'SettingsAppearanceGroup'
    $entry = Wait-Control 'ShowPlaygroundNavigation'
    $toggle = $entry.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $entryStates = @($toggle.Current.ToggleState.ToString())
    foreach ($round in 1,2) {
        $toggle.Toggle()
        $watch = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 120
            $entry = Wait-Control 'ShowPlaygroundNavigation'
            $toggle = $entry.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
            $enabled = $toggle.Current.ToggleState.ToString() -eq 'On'
            $nav = Find-Control 'PlaygroundNavigation'
            if (($null -ne $nav) -eq $enabled -and $toggle.Current.ToggleState.ToString() -ne $entryStates[-1]) { break }
            if ($watch.Elapsed.TotalSeconds -gt 8) { throw 'Chat entry did not follow the saved setting' }
        } while ($true)
        $entryStates += $toggle.Current.ToggleState.ToString()
    }
    if ($entryStates[0] -ne $entryStates[2]) { throw 'Initial chat entry visibility was not restored' }
    $null = Send-Action @{action='page';value='Library'} 'return-home'
    [ordered]@{ guides=@($guides | ForEach-Object { $_.verified }); processId=$process.Id; signedOutBefore=$first; connected=$signedIn; signedOutAfter=$signedOut;
        accountPicker=$accountId; chatEntryToggle=$entryStates; provider='Synthetic Test'; realLogin=$false; realApi=$false } |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Output 'help-chat.json') -Encoding utf8
}
