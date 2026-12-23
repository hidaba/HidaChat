Imports System

''' <summary>Pure decisions shared by the runtime and regression tests.</summary>
Friend NotInheritable Class SessionRecoveryPolicy
    Public Enum RecoveryAction
        Observe
        Reload
        Recreate
    End Enum

    Public Shared Function ForFailure(kind As String) As RecoveryAction
        Select Case kind
            Case "BrowserProcessExited"
                Return RecoveryAction.Recreate
            Case "RenderProcessExited"
                Return RecoveryAction.Reload
            Case Else
                ' GPU/utility failures recover natively. Unresponsive is NOT a crash.
                Return RecoveryAction.Observe
        End Select
    End Function

    Public Shared Function IsTrustedStorageOrigin(value As String) As Boolean
        Dim parsed As Uri = Nothing
        If Not Uri.TryCreate(value, UriKind.Absolute, parsed) Then Return False
        Return parsed.Scheme = Uri.UriSchemeHttps AndAlso parsed.Port = 443 AndAlso
            String.IsNullOrEmpty(parsed.UserInfo) AndAlso
            (parsed.Host.Equals("web.whatsapp.com", StringComparison.OrdinalIgnoreCase) OrElse
             parsed.Host.Equals("web.telegram.org", StringComparison.OrdinalIgnoreCase) OrElse
             parsed.Host.Equals("discord.com", StringComparison.OrdinalIgnoreCase))
    End Function

    ''' <summary>
    ''' Returns True when network staging profiles must be pre-synced from master before
    ''' creating the shared CoreWebView2Environment so msedgewebview2.exe cannot lock profile folders.
    ''' </summary>
    Public Shared Function ShouldPreSyncBeforeSharedEnvironment(isRunningOnNetwork As Boolean,
                                                                enableNetworkProfileStaging As Boolean,
                                                                sharedEnvironmentAlreadyCreated As Boolean) As Boolean
        Return isRunningOnNetwork AndAlso enableNetworkProfileStaging AndAlso Not sharedEnvironmentAlreadyCreated
    End Function

    ''' <summary>
    ''' Returns True for platforms whose authentication credentials and cryptographic session state
    ''' live inside IndexedDB (e.g., WhatsApp Web Signal/Multi-Device keys).
    ''' </summary>
    Public Shared Function RequiresIndexedDbForSession(platform As ChatPlatform) As Boolean
        Return platform = ChatPlatform.WhatsApp
    End Function

    ''' <summary>
    ''' Returns True only when an automatic IndexedDB wipe can safely run without revoking the user's login session.
    ''' WhatsApp Web must never have its IndexedDB wiped automatically without explicit user confirmation.
    ''' </summary>
    Public Shared Function ShouldAutoWipeIndexedDb(platform As ChatPlatform) As Boolean
        Return Not RequiresIndexedDbForSession(platform)
    End Function

    ''' <summary>
    ''' Returns the bounded wait timeout (ms) for graceful WebView2 shutdown.
    ''' During Windows session ending (WM_QUERYENDSESSION), stay within Windows' default 5-second budget.
    ''' </summary>
    Public Shared Function GetShutdownWaitTimeoutMs(isSessionEnding As Boolean) As Integer
        Return If(isSessionEnding, 4000, 10000)
    End Function

    ''' <summary>
    ''' Returns True if the platform can safely roam a single binary Chromium profile across different Windows PCs/users.
    ''' WhatsApp Web returns False because Chromium DPAPI cookies are machine/user-bound and WhatsApp Signal ratchet keys
    ''' diverge when roamed across PCs (WhatsApp natively supports multiple independent linked devices instead) (TASK-0141).
    ''' </summary>
    Public Shared Function AllowsCrossMachineProfileSync(platform As ChatPlatform) As Boolean
        Return Not RequiresIndexedDbForSession(platform)
    End Function

    ''' <summary>
    ''' Returns True when the recorded sync metadata belongs to the same Windows machine and user account.
    ''' </summary>
    Public Shared Function IsSameMachineAndUser(stateMachine As String,
                                                stateUser As String,
                                                currentMachine As String,
                                                currentUser As String) As Boolean
        If String.IsNullOrWhiteSpace(stateMachine) OrElse String.IsNullOrWhiteSpace(stateUser) OrElse
           String.IsNullOrWhiteSpace(currentMachine) OrElse String.IsNullOrWhiteSpace(currentUser) Then
            Return False
        End If
        Return String.Equals(stateMachine.Trim(), currentMachine.Trim(), StringComparison.OrdinalIgnoreCase) AndAlso
               String.Equals(stateUser.Trim(), currentUser.Trim(), StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Returns False when exporting the local profile would overwrite a healthy network master with a logged-out WhatsApp session (qr-visible) (TASK-0141).
    ''' </summary>
    Public Shared Function ShouldExportProfileToMaster(platform As ChatPlatform, lastKnownSessionUiState As String) As Boolean
        If platform = ChatPlatform.WhatsApp AndAlso
           String.Equals(If(lastKnownSessionUiState, "").Trim(), "qr-visible", StringComparison.OrdinalIgnoreCase) Then
            Return False
        End If
        Return True
    End Function
End Class
