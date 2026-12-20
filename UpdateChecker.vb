Imports System.IO
Imports System.IO.Compression
Imports System.Net.Http
Imports System.Net.Http.Headers
Imports System.Net.NetworkInformation
Imports System.Diagnostics
Imports System.Threading
Imports System.Threading.Tasks
Imports System.Windows
Imports System.Text.Json
Imports System.Security.Cryptography
Imports System.Security.Cryptography.X509Certificates
Imports System.Text.RegularExpressions

''' <summary>
''' Gestisce il controllo, download ed installazione automatica degli aggiornamenti tramite GitHub Releases o cartella di rete locale (OTA).
''' </summary>
Public Class UpdateChecker
    Private Shared ReadOnly _checkState As New UpdateCheckState()
    Private Shared ReadOnly _httpClient As New HttpClient()
    Private Shared ReadOnly _downloadClient As HttpClient = UpdateDownloadPolicy.CreateDedicatedDownloadClient(Constants.AppVersion)
    Private Shared ReadOnly _logLock As New Object()
    Private Shared ReadOnly _startupRetryLock As New Object()
    Private Shared _startupRetryHooked As Boolean = False
    Private Shared _startupRetryAttempted As Boolean = False
    Private Shared _startupRetryCts As CancellationTokenSource = Nothing
    Private Shared _startupSettings As SettingsController = Nothing
    Private Shared _startupAccountManager As AccountManager = Nothing

    Shared Sub New()
        _httpClient.Timeout = TimeSpan.FromSeconds(15)
        _httpClient.DefaultRequestHeaders.UserAgent.Add(New ProductInfoHeaderValue("HidaChat-App", Constants.AppVersion))
        _httpClient.DefaultRequestHeaders.Accept.Add(New MediaTypeWithQualityHeaderValue("application/json"))
    End Sub

    ''' <summary>
    ''' Registra un messaggio di log su Debug e sul file portabile 'data/updates.log'.
    ''' </summary>
    Private Shared Sub Log(message As String)
        Dim logLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}"
        Debug.WriteLine(logLine)
        Try
            Dim dataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data")
            If Not Directory.Exists(dataDir) Then
                Directory.CreateDirectory(dataDir)
            End If
            Dim logFile = Path.Combine(dataDir, "updates.log")
            SyncLock _logLock
                Dim fi As New FileInfo(logFile)
                If fi.Exists AndAlso fi.Length > 1024 * 1024 Then
                    Dim oldLog = Path.Combine(dataDir, "updates.log.old")
                    If File.Exists(oldLog) Then File.Delete(oldLog)
                    File.Move(logFile, oldLog)
                End If
                File.AppendAllText(logFile, logLine & Environment.NewLine)
            End SyncLock
        Catch
            ' Fail-silent per prevenire eccezioni I/O nel logging
        End Try
    End Sub

    ''' <summary>
    ''' Displays a modal MessageBox safely marshaled onto the WPF UI Dispatcher.
    ''' </summary>
    Private Shared Sub ShowMessageBox(message As String, caption As String, button As MessageBoxButton, image As MessageBoxImage)
        If Application.Current IsNot Nothing AndAlso Application.Current.Dispatcher IsNot Nothing Then
            If Application.Current.Dispatcher.CheckAccess() Then
                MessageBox.Show(message, caption, button, image)
            Else
                Application.Current.Dispatcher.Invoke(Sub() MessageBox.Show(message, caption, button, image))
            End If
        Else
            MessageBox.Show(message, caption, button, image)
        End If
    End Sub

    ''' <summary>
    ''' Displays a confirmation MessageBox safely marshaled onto the WPF UI Dispatcher and returns the user's choice.
    ''' </summary>
    Private Shared Function ShowMessageBoxConfirm(message As String, caption As String, button As MessageBoxButton, image As MessageBoxImage) As MessageBoxResult
        If Application.Current IsNot Nothing AndAlso Application.Current.Dispatcher IsNot Nothing Then
            If Application.Current.Dispatcher.CheckAccess() Then
                Return MessageBox.Show(message, caption, button, image)
            Else
                Return Application.Current.Dispatcher.Invoke(Function() MessageBox.Show(message, caption, button, image))
            End If
        Else
            Return MessageBox.Show(message, caption, button, image)
        End If
    End Function

    Private Shared Sub ShowPolicyDialog(decision As UpdateCheckDecision)
        If decision Is Nothing OrElse Not decision.ShouldNotifyUser OrElse String.IsNullOrWhiteSpace(decision.DialogMessage) Then
            Return
        End If
        ShowMessageBox(
            decision.DialogMessage,
            decision.DialogTitle,
            MessageBoxButton.OK,
            MapDialogImage(decision.DialogSeverity)
        )
    End Sub

    Private Shared Function ShowPolicyConfirmDialog(decision As UpdateCheckDecision, Optional button As MessageBoxButton = MessageBoxButton.YesNo) As MessageBoxResult
        If decision Is Nothing OrElse String.IsNullOrWhiteSpace(decision.DialogMessage) Then
            Return MessageBoxResult.No
        End If
        Return ShowMessageBoxConfirm(
            decision.DialogMessage,
            decision.DialogTitle,
            button,
            MapDialogImage(decision.DialogSeverity)
        )
    End Function

    ''' <summary>
    ''' Strips leading 'v' prefix and whitespace from a version string (e.g. "v1.2.0" -> "1.2.0").
    ''' </summary>
    Private Shared Function CleanVersionString(verStr As String) As String
        Return UpdateCheckPolicy.CleanVersionString(verStr)
    End Function

    ''' <summary>
    ''' Compares two SemVer pre-release identifiers or suffixes (e.g. "beta2" vs "beta10").
    ''' </summary>
    Friend Shared Function ComparePrerelease(preA As String, preB As String) As Integer
        Return UpdateCheckPolicy.ComparePrerelease(preA, preB)
    End Function

    ''' <summary>
    ''' Returns True if the remote version is strictly newer than the current version.
    ''' </summary>
    Public Shared Function IsNewerVersion(remote As String, current As String) As Boolean
        Return UpdateCheckPolicy.IsNewerVersion(remote, current)
    End Function

    Private Shared Function MapDialogImage(severity As UpdateDialogSeverity) As MessageBoxImage
        Select Case severity
            Case UpdateDialogSeverity.Information
                Return MessageBoxImage.Information
            Case UpdateDialogSeverity.Warning
                Return MessageBoxImage.Warning
            Case UpdateDialogSeverity.ErrorAlert
                Return MessageBoxImage.Error
            Case UpdateDialogSeverity.Question
                Return MessageBoxImage.Question
            Case Else
                Return MessageBoxImage.None
        End Select
    End Function

    Private Shared Sub EnsureStartupRetryHook(settings As SettingsController, accountManager As AccountManager)
        SyncLock _startupRetryLock
            _startupSettings = settings
            _startupAccountManager = accountManager
            If Not _startupRetryHooked AndAlso Not _checkState.HasChecked Then
                AddHandler NetworkChange.NetworkAvailabilityChanged, AddressOf OnNetworkAvailabilityChanged
                _startupRetryHooked = True
            End If
        End SyncLock
    End Sub

    Private Shared Sub OnNetworkAvailabilityChanged(sender As Object, e As NetworkAvailabilityEventArgs)
        If Not e.IsAvailable OrElse _checkState.HasChecked Then Return

        Dim settings As SettingsController
        Dim accountManager As AccountManager
        SyncLock _startupRetryLock
            settings = _startupSettings
            accountManager = _startupAccountManager
        End SyncLock

        If settings Is Nothing OrElse Not settings.CheckForUpdates Then Return

        Log("Network availability restored; retrying startup update check.")
        Dim ignore = Task.Run(Async Function()
                                  Await Task.Delay(TimeSpan.FromSeconds(2))
                                  If Not _checkState.HasChecked Then
                                      Await CheckForUpdatesAsync(settings, accountManager, force:=False)
                                  End If
                              End Function)
    End Sub

    Private Shared Sub ScheduleDelayedStartupRetry(settings As SettingsController, accountManager As AccountManager)
        If settings Is Nothing OrElse Not settings.CheckForUpdates OrElse _checkState.HasChecked Then Return

        Dim token As CancellationToken
        SyncLock _startupRetryLock
            If _startupRetryAttempted OrElse _startupRetryCts IsNot Nothing Then Return
            _startupRetryAttempted = True
            _startupRetryCts = New CancellationTokenSource()
            token = _startupRetryCts.Token
        End SyncLock

        Dim ignore = Task.Run(Async Function()
                                  Try
                                      Await Task.Delay(TimeSpan.FromSeconds(30), token)
                                      If Not token.IsCancellationRequested AndAlso Not _checkState.HasChecked AndAlso settings.CheckForUpdates Then
                                          Log("Retrying startup update check after transient initial failure.")
                                          Await CheckForUpdatesAsync(settings, accountManager, force:=False)
                                      End If
                                  Catch ex As OperationCanceledException
                                      ' Cancelled on shutdown or after a successful check.
                                  Catch ex As Exception
                                      Log($"Delayed startup update retry error: {ex.Message}")
                                  Finally
                                      SyncLock _startupRetryLock
                                          If _startupRetryCts IsNot Nothing Then
                                              _startupRetryCts.Dispose()
                                              _startupRetryCts = Nothing
                                          End If
                                      End SyncLock
                                  End Try
                              End Function)
    End Sub

    ''' <summary>
    ''' Cancels any pending startup update retry timer and detaches the network availability listener.
    ''' </summary>
    Public Shared Sub CancelPendingStartupRetry()
        SyncLock _startupRetryLock
            If _startupRetryHooked Then
                RemoveHandler NetworkChange.NetworkAvailabilityChanged, AddressOf OnNetworkAvailabilityChanged
                _startupRetryHooked = False
            End If
            If _startupRetryCts IsNot Nothing Then
                Try
                    _startupRetryCts.Cancel()
                    _startupRetryCts.Dispose()
                Catch
                End Try
                _startupRetryCts = Nothing
            End If
        End SyncLock
    End Sub

    ''' <summary>
    ''' Checks for updates on GitHub Releases and performs download and installation when appropriate.
    ''' Prevents concurrent update checks or installations within the same installation.
    ''' </summary>
    ''' <param name="settings">User settings controller.</param>
    ''' <param name="accountManager">Account manager instance.</param>
    ''' <param name="force">When True, forces a manual check regardless of startup auto-check settings.</param>
    Public Shared Async Function CheckForUpdatesAsync(
        settings As SettingsController,
        accountManager As AccountManager,
        Optional force As Boolean = False
    ) As Task
        If Not force AndAlso _checkState.HasChecked Then Return

        Dim installDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName)
        Dim loc = UpdateCheckPolicy.ResolveLocalizations(settings?.Localizations)
        Dim checkUpdatesEnabled = If(settings IsNot Nothing, settings.CheckForUpdates, True)
        Dim useBeta = If(settings IsNot Nothing, settings.UseBetaChannel, False)

        If Not force AndAlso checkUpdatesEnabled Then
            EnsureStartupRetryHook(settings, accountManager)
        End If

        Try
            Dim decision = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=_checkState,
                httpClient:=_httpClient,
                useBeta:=useBeta,
                checkForUpdatesEnabled:=checkUpdatesEnabled,
                currentVersion:=Constants.AppVersion,
                force:=force,
                loc:=loc,
                onUpdateAvailableAsync:=Function(releaseInfo) PerformUpdateFromGitHubAsync(releaseInfo, installDir, settings, isManualCheck:=force),
                logAction:=AddressOf Log
            )

            If decision.CheckSucceeded Then
                CancelPendingStartupRetry()
            ElseIf decision.ShouldScheduleStartupRetry AndAlso Not _checkState.HasChecked Then
                ScheduleDelayedStartupRetry(settings, accountManager)
            End If

            ShowPolicyDialog(decision)
        Catch ex As Exception
            Log($"GitHub update check error: {ex.Message}")
            If force Then
                ShowPolicyDialog(UpdateCheckPolicy.BuildUpdateCheckFailedDialog(loc, ex.Message))
            End If
        End Try
    End Function

    ''' <summary>
    ''' Extracts a valid SHA-256 hash (64 hex characters) paired with the target filename
    ''' or present as a single unambiguous checksum hash (Fail-Closed).
    ''' </summary>
    Friend Shared Function ExtractSha256FromText(text As String, Optional filename As String = Nothing) As String
        Return UpdateIntegrityPolicy.ExtractSha256FromText(text, filename)
    End Function

    ''' <summary>
    ''' Computes the lowercase hexadecimal SHA-256 hash directly from a stream.
    ''' </summary>
    Private Shared Async Function ComputeSha256Async(stream As Stream) As Task(Of String)
        Return Await UpdateIntegrityPolicy.ComputeSha256Async(stream)
    End Function

    ''' <summary>
    ''' Computes the lowercase hexadecimal SHA-256 hash for a byte array.
    ''' </summary>
    Private Shared Function ComputeSha256(data As Byte()) As String
        Return UpdateIntegrityPolicy.ComputeSha256(data)
    End Function

    ''' <summary>
    ''' Verifica la presenza e la validità crittografica della firma digitale Authenticode sull'eseguibile.
    ''' Restituisce (HasSignature, IsValid, SignerName).
    ''' </summary>
    Private Shared Function VerifyAuthenticodeSignature(filePath As String) As (HasSignature As Boolean, IsValid As Boolean, SignerName As String)
        If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
            Return (False, False, String.Empty)
        End If
        Try
#Disable Warning SYSLIB0057
            Dim rawCert = X509Certificate.CreateFromSignedFile(filePath)
#Enable Warning SYSLIB0057
            If rawCert IsNot Nothing Then
                Using cert2 As New X509Certificate2(rawCert)
                    Dim isValid = cert2.Verify()
                    Return (True, isValid, cert2.Subject)
                End Using
            End If
        Catch
        End Try
        Return (False, False, String.Empty)
    End Function

    ''' <summary>
    ''' Streams the update ZIP archive from GitHub Releases to disk, verifies SHA-256 integrity (Fail-Closed)
    ''' and optional Authenticode signature, protects active sessions and installation with locks,
    ''' runs awaited obsolete-session cleanup, extracts files, and launches the updater process.
    ''' </summary>
    Private Shared Async Function PerformUpdateFromGitHubAsync(
        releaseInfo As UpdateReleaseInfo,
        installDir As String,
        settings As SettingsController,
        Optional isManualCheck As Boolean = False
    ) As Task
        Dim latestVersion = releaseInfo.Version
        Dim downloadUrl = releaseInfo.DownloadUrl
        Dim loc = UpdateCheckPolicy.ResolveLocalizations(settings?.Localizations)

        ' Pre-check write permissions in the current installation directory
        If Not UpdateCheckPolicy.HasInstallDirectoryWritePermission(installDir) Then
            ShowPolicyDialog(UpdateCheckPolicy.BuildInsufficientPermissionsDialog(loc, latestVersion))
            Return
        End If

        ' Acquire per-installation lock to prevent concurrent updates of the same installation (TASK-0086)
        Dim installLock As InstallationUpdateLock = Nothing
        If Not InstallationUpdateLock.TryAcquire(installDir, installLock) Then
            Log($"Concurrent update prevented: another update is already active for installation '{installDir}'.")
            If isManualCheck Then
                ShowPolicyDialog(UpdateCheckPolicy.BuildUpdateAlreadyInProgressDialog(loc))
            End If
            Return
        End If

        Using installLock
            Dim result = ShowPolicyConfirmDialog(UpdateCheckPolicy.BuildUpdateAvailablePromptDialog(loc, latestVersion))

            If result <> MessageBoxResult.Yes Then Return

            If Application.Current IsNot Nothing Then
                Try
                    If Application.Current.Dispatcher.CheckAccess() Then
                        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait
                    Else
                        Application.Current.Dispatcher.Invoke(Sub()
                            System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait
                        End Sub)
                    End If
                Catch
                End Try
            End If

            ' 1. Verify SHA-256 cryptographic checksum availability (Fail-Closed).
            ' Prefer attached checksum asset(s) over release notes when available.
            Dim checksumUrls As IEnumerable(Of String) = releaseInfo.ChecksumAssetUrls
            If (releaseInfo.ChecksumAssetUrls Is Nothing OrElse releaseInfo.ChecksumAssetUrls.Count = 0) AndAlso Not String.IsNullOrEmpty(releaseInfo.Sha256Url) Then
                checksumUrls = New String() {releaseInfo.Sha256Url}
            End If

            Dim expectedHash = Await UpdateIntegrityPolicy.ResolveExpectedSha256Async(
                checksumAssetUrls:=checksumUrls,
                releaseNotes:=releaseInfo.Notes,
                zipFileName:=releaseInfo.ZipFileName,
                fetchTextAsync:=Function(url) _httpClient.GetStringAsync(url),
                logAction:=AddressOf Log
            )

            ' FAIL-CLOSED: Abort strictly if no verifiable SHA-256 checksum matching the target ZIP is available.
            If String.IsNullOrEmpty(expectedHash) Then
                Log("Security fail-closed: no valid SHA-256 checksum found for this release.")
                If Application.Current IsNot Nothing Then
                    Try
                        If Application.Current.Dispatcher.CheckAccess() Then
                            System.Windows.Input.Mouse.OverrideCursor = Nothing
                        Else
                            Application.Current.Dispatcher.Invoke(Sub()
                                System.Windows.Input.Mouse.OverrideCursor = Nothing
                            End Sub)
                        End If
                    Catch
                    End Try
                End If
                ShowPolicyDialog(UpdateCheckPolicy.BuildMissingChecksumDialog(loc))
                Return
            End If

            Dim tempRoot = Path.GetTempPath()
            Dim updateSessionId = UpdateSessionPolicy.CreateSessionId()
            Dim sessionLock As UpdateSessionLock = Nothing
            If Not UpdateSessionLock.TryAcquire(tempRoot, updateSessionId, installDir, sessionLock) Then
                Throw New IOException($"Unable to acquire exclusive update session lock for session '{updateSessionId}'.")
            End If

            Dim tempZipPath = sessionLock.TempZipPath
            Dim tempDir = sessionLock.TempDir
            Dim updateLaunched As Boolean = False
            Dim dialog As UpdateProgressDialog = Nothing

            Try
                ' Identify genuinely obsolete sessions first, exclude the current session, protect active locked sessions,
                ' and await completion before downloading or extracting files (TASK-0086).
                Try
                    Dim cleanedCount = Await UpdateSessionPolicy.CleanupObsoleteSessionsAsync(
                        tempRoot:=tempRoot,
                        currentSessionId:=updateSessionId,
                        currentTempDir:=tempDir,
                        currentTempZipPath:=tempZipPath
                    )
                    If cleanedCount > 0 Then
                        Log($"Cleaned up {cleanedCount} obsolete update session(s) before download.")
                    End If
                Catch cleanupEx As Exception
                    Log($"Obsolete update session cleanup warning: {cleanupEx.Message}")
                End Try

                Try
                    If File.Exists(tempZipPath) Then File.Delete(tempZipPath)
                Catch
                End Try

                ' Show the update progress dialog
                If Application.Current IsNot Nothing AndAlso Application.Current.Dispatcher IsNot Nothing Then
                    If Application.Current.Dispatcher.CheckAccess() Then
                        dialog = New UpdateProgressDialog(loc, latestVersion)
                        dialog.Show()
                    Else
                        Application.Current.Dispatcher.Invoke(Sub()
                            dialog = New UpdateProgressDialog(loc, latestVersion)
                            dialog.Show()
                        End Sub)
                    End If
                End If

                Try
                    ' 2. Stream ZIP archive from GitHub directly to disk with live progress reporting (TASK-0117)
                    Log($"Downloading update zip (streaming) from: {downloadUrl}")
                    Using cts As New CancellationTokenSource(UpdateDownloadPolicy.DefaultDownloadTimeout)
                        Dim ct = cts.Token
                        Dim progress = New Progress(Of UpdateDownloadPolicy.DownloadProgressReport)(Sub(report)
                            If dialog IsNot Nothing Then
                                If Not report.IsIndeterminate Then
                                    Dim info = UpdateCheckPolicy.FormatDownloadProgressText(
                                        loc,
                                        report.FormattedDownloadedMb,
                                        report.FormattedTotalMb,
                                        Math.Floor(report.Percentage).ToString()
                                    )
                                    dialog.SetProgress(report.Percentage, progressText:=info)
                                Else
                                    dialog.SetProgress(-1, progressText:=$"{report.FormattedDownloadedMb} MB")
                                End If
                            End If
                        End Sub)

                        Await UpdateDownloadPolicy.DownloadFileStreamingAsync(downloadUrl, tempZipPath, _downloadClient, progress, ct)
                    End Using
                Catch ex As Exception
                    Log($"Download failed or timed out: {ex.Message}")
                    If dialog IsNot Nothing Then
                        Try
                            dialog.Close()
                        Catch
                        End Try
                        dialog = Nothing
                    End If
                    ShowPolicyDialog(UpdateCheckPolicy.BuildDownloadErrorDialog(loc, ex.Message))
                    Return
                End Try

                ' 3. Verify cryptographic SHA-256 integrity directly from downloaded file
                If dialog IsNot Nothing Then
                    dialog.SetIndeterminate(True)
                    dialog.UpdateStatus(
                        UpdateCheckPolicy.GetUpdateStageText(loc, "update_stage_verifying", "Verifying SHA-256 integrity and digital signature..."),
                        ""
                    )
                End If

                Dim integrityResult = Await UpdateIntegrityPolicy.VerifyFileSha256Async(tempZipPath, expectedHash)
                Dim computedSha256 = integrityResult.ComputedHash
                Log($"Downloaded update file SHA-256: {computedSha256}")

                If Not integrityResult.IsAllowed Then
                    If dialog IsNot Nothing Then
                        Try
                            dialog.Close()
                        Catch
                        End Try
                        dialog = Nothing
                    End If
                    If integrityResult.Status = IntegrityCheckStatus.MissingChecksum Then
                        Log("Security fail-closed: expected SHA-256 checksum was missing during verification.")
                        ShowPolicyDialog(UpdateCheckPolicy.BuildMissingChecksumDialog(loc))
                    Else
                        Log($"SHA-256 mismatch! Computed: {computedSha256}, Expected: {integrityResult.ExpectedHash}")
                        ShowPolicyDialog(UpdateCheckPolicy.BuildChecksumMismatchDialog(loc, computedSha256, integrityResult.ExpectedHash))
                    End If
                    Return
                Else
                    Log($"Update integrity verified successfully with SHA-256: {computedSha256}")
                End If

                ' 4. Extract archive into the locked session directory
                If dialog IsNot Nothing Then
                    dialog.UpdateStatus(
                        UpdateCheckPolicy.GetUpdateStageText(loc, "update_stage_extracting", "Extracting update files..."),
                        ""
                    )
                End If

                If Directory.Exists(tempDir) Then
                    Try
                        Directory.Delete(tempDir, True)
                    Catch
                        tempDir = Path.Combine(tempRoot, $"HidaChat_Update_{updateSessionId}_{Guid.NewGuid():N}")
                    End Try
                End If
                Directory.CreateDirectory(tempDir)
                ZipFile.ExtractToDirectory(tempZipPath, tempDir, True)

                ' Resolve updater executable via direct check or single-level subdirectory resolution (TASK-0120)
                Dim sourceDir = tempDir
                Dim resolvedExe = UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(tempDir, "HidaChat.exe")
                If Not String.IsNullOrEmpty(resolvedExe) Then
                    sourceDir = Path.GetDirectoryName(resolvedExe)

                    ' 4b. Verify Authenticode digital signature when present on the executable
                    Dim auth = VerifyAuthenticodeSignature(resolvedExe)
                    If auth.HasSignature Then
                        Log($"Authenticode signature detected: Valid={auth.IsValid}, Signer={auth.SignerName}")
                        If Not auth.IsValid Then
                            Log("Security abort: Authenticode signature is present but INVALID.")
                            If dialog IsNot Nothing Then
                                Try
                                    dialog.Close()
                                Catch
                                End Try
                                dialog = Nothing
                            End If
                            ShowPolicyDialog(UpdateCheckPolicy.BuildInvalidSignatureDialog(loc))
                            Return
                        End If
                    Else
                        Log("Authenticode signature not present on update binary (verified via SHA-256).")
                    End If
                End If

                ' 5. Hand off to compiled (.NET / WPF) updater process
                If dialog IsNot Nothing Then
                    dialog.UpdateStatus(
                        UpdateCheckPolicy.GetUpdateStageText(loc, "update_stage_closing", "Closing HidaChat and preparing file replacement..."),
                        ""
                    )
                End If

                Dim updaterExe = If(Not String.IsNullOrEmpty(resolvedExe), resolvedExe, Path.Combine(sourceDir, "HidaChat.exe"))
                If Not File.Exists(updaterExe) Then
                    Throw New FileNotFoundException("HidaChat.exe not found in extracted update directory.", updaterExe)
                End If

                ' 6. Persist application state and release resources (settings, tsnetd, and accounts)
                Dim mainWin As MainWindow = Nothing
                If Application.Current IsNot Nothing Then
                    If Application.Current.Dispatcher.CheckAccess() Then
                        mainWin = TryCast(Application.Current.MainWindow, MainWindow)
                    Else
                        Application.Current.Dispatcher.Invoke(Sub()
                            mainWin = TryCast(Application.Current.MainWindow, MainWindow)
                        End Sub)
                    End If
                End If

                If mainWin IsNot Nothing Then
                    Try
                        If Application.Current.Dispatcher.CheckAccess() Then
                            Await mainWin.ForceExitForUpdateAsync()
                        Else
                            Dim op = Application.Current.Dispatcher.InvokeAsync(Async Function()
                                Await mainWin.ForceExitForUpdateAsync()
                            End Function)
                            Await op.Task.Unwrap()
                        End If
                    Catch ex As Exception
                        Throw New IOException("Update cancelled: orderly browser shutdown failed.", ex)
                    End Try
                Else
                    Throw New IOException("Update cancelled: the main window is not available for orderly shutdown.")
                End If

                ' Double-check tsnetd child process has completely exited before handing off to updater (TASK-0118)
                Try
                    Await TsnetManager.Instance.WaitForProcessExitAsync(timeoutMs:=2000)
                Catch ex As Exception
                    Log($"TsnetManager exit verification warning: {ex.Message}")
                End Try

                ' Close caller progress dialog prior to handoff
                If dialog IsNot Nothing Then
                    Try
                        dialog.Close()
                    Catch
                    End Try
                    dialog = Nothing
                End If

                ' Launch the autonomous updater process (with batch fallback) inside a protected handoff
                ' so any Process.Start failure after ForceExitForUpdateAsync displays an error dialog,
                ' logs to updates.log, offers restart, and cleanly exits instead of leaving a zombie state (TASK-0122).
                Dim safeSourceDir = UpdateScriptPolicy.NormalizePathForArgument(sourceDir)
                Dim safeInstallDir = UpdateScriptPolicy.NormalizePathForArgument(installDir)
                Dim safeTempDir = UpdateScriptPolicy.NormalizePathForArgument(tempDir)
                Dim safeTempZipPath = UpdateScriptPolicy.NormalizePathForArgument(tempZipPath)
                Dim langCode = If(loc?.CurrentLanguage, "en")
                Dim updaterArgs = $"--apply-update {Environment.ProcessId} ""{safeSourceDir}"" ""{safeInstallDir}"" ""{latestVersion}"" ""{langCode}"" ""{safeTempZipPath}"" ""{safeTempDir}"""
                Log($"Starting updater process: {updaterExe} {updaterArgs}")

                UpdateCheckPolicy.ExecuteUpdaterHandoff(
                    updaterExe:=updaterExe,
                    updaterArgs:=updaterArgs,
                    sourceDir:=sourceDir,
                    installDir:=installDir,
                    latestVersion:=latestVersion,
                    callerPid:=Environment.ProcessId,
                    tempRoot:=tempRoot,
                    tempDir:=tempDir,
                    tempZipPath:=tempZipPath,
                    updateSessionId:=updateSessionId,
                    logFilePath:=Path.Combine(installDir, "data", "updates.log"),
                    loc:=loc,
                    onLaunchSucceeded:=Sub()
                        updateLaunched = True
                        ' Preserve the lock file path on disk so the updater process can re-acquire it after caller exit.
                        sessionLock.KeepLockFileOnDispose = True
                    End Sub,
                    cleanupBeforeDialogAction:=Sub()
                        If Application.Current IsNot Nothing Then
                            Try
                                If Application.Current.Dispatcher.CheckAccess() Then
                                    System.Windows.Input.Mouse.OverrideCursor = Nothing
                                Else
                                    Application.Current.Dispatcher.Invoke(Sub()
                                        System.Windows.Input.Mouse.OverrideCursor = Nothing
                                    End Sub)
                                End If
                            Catch
                            End Try
                        End If

                        If sessionLock IsNot Nothing Then
                            Try
                                sessionLock.KeepLockFileOnDispose = False
                                sessionLock.Dispose()
                            Catch
                            End Try
                            sessionLock = Nothing
                        End If

                        Try
                            If File.Exists(tempZipPath) Then File.Delete(tempZipPath)
                        Catch
                        End Try
                        Try
                            If Directory.Exists(tempDir) Then Directory.Delete(tempDir, True)
                        Catch
                        End Try

                        If installLock IsNot Nothing Then
                            Try
                                installLock.Dispose()
                            Catch
                            End Try
                        End If
                    End Sub,
                    confirmRestartFunc:=Function(message, title)
                        Return ShowMessageBoxConfirm(message, title, MessageBoxButton.YesNo, MessageBoxImage.Error) = MessageBoxResult.Yes
                    End Function,
                    showErrorAction:=Sub(message, title)
                        ShowMessageBox(message, title, MessageBoxButton.OK, MessageBoxImage.Error)
                    End Sub,
                    exitProcessAction:=Sub(exitCode)
                        Environment.Exit(exitCode)
                    End Sub,
                    logAction:=AddressOf Log
                )

            Catch ex As Exception
                Log($"Update execution failed: {ex.Message}")
                If dialog IsNot Nothing Then
                    Try
                        dialog.Close()
                    Catch
                    End Try
                    dialog = Nothing
                End If
                ShowPolicyDialog(UpdateCheckPolicy.BuildInstallErrorDialog(loc, ex.Message))
            Finally
                If dialog IsNot Nothing Then
                    Try
                        dialog.Close()
                    Catch
                    End Try
                    dialog = Nothing
                End If
                If Application.Current IsNot Nothing Then
                    Try
                        If Application.Current.Dispatcher.CheckAccess() Then
                            System.Windows.Input.Mouse.OverrideCursor = Nothing
                        Else
                            Application.Current.Dispatcher.Invoke(Sub()
                                System.Windows.Input.Mouse.OverrideCursor = Nothing
                            End Sub)
                        End If
                    Catch
                    End Try
                End If
                If sessionLock IsNot Nothing Then
                    If updateLaunched Then
                        sessionLock.KeepLockFileOnDispose = True
                    End If
                    sessionLock.Dispose()
                End If
                If Not updateLaunched Then
                    Try
                        If File.Exists(tempZipPath) Then File.Delete(tempZipPath)
                    Catch
                    End Try
                    Try
                        If Directory.Exists(tempDir) Then Directory.Delete(tempDir, True)
                    Catch
                    End Try
                End If
            End Try
        End Using
    End Function
End Class

