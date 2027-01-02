Imports System.Threading.Tasks
Imports System.IO
Imports System.ComponentModel
Imports System.Runtime.InteropServices
Imports System.Windows.Interop
Imports System.Windows.Media.Effects
Imports Microsoft.Web.WebView2.Wpf
Imports Microsoft.Toolkit.Uwp.Notifications
Imports HidaChat.UI.Theme

''' <summary>
''' Main WPF application window managing multi-account WebView2 tabs, Windows tray icon,
''' centralized Fluent theming, and desktop notifications.
''' </summary>
Public Class MainWindow
    Private ReadOnly _settingsController As New SettingsController()
    Private _accountManager As AccountManager
    Private _trayIcon As System.Windows.Forms.NotifyIcon
    Private _allowExit As Boolean = False
    Private _dndTimer As System.Windows.Threading.DispatcherTimer
    Private _hibernationTimer As System.Windows.Threading.DispatcherTimer
    Private _appLockIdleTimer As System.Windows.Threading.DispatcherTimer
    Private _isAppLocked As Boolean = False
    Private _lastUnlockUtc As DateTime = DateTime.UtcNow
    Private _failedUnlockAttempts As Integer = 0
    Private _unlockCooldownUntilUtc As DateTime = DateTime.MinValue
    Private ReadOnly _recreationTasks As New Dictionary(Of String, Task)(StringComparer.OrdinalIgnoreCase)
    Private Const AccountTabDragFormat As String = "HidaChat.AccountTabId"
    Private _tabDragStartPoint As System.Windows.Point
    Private _tabDragSourceAccountId As String = Nothing

    Public Sub New()
        InitializeComponent()
        If Not DesignerProperties.GetIsInDesignMode(Me) Then
            ThemeManager.Instance.RegisterWindow(Me)
            AddHandler Me.Closed, Sub() ThemeManager.Instance.UnregisterWindow(Me)
        End If
        VersionText.Text = "v" & Constants.AppVersion
        _accountManager = New AccountManager(_settingsController)
    End Sub

#Region "Win32 Interop - Taskbar & Window Sizing"

    <StructLayout(LayoutKind.Sequential)>
    Private Structure POINT
        Public x As Integer
        Public y As Integer
    End Structure

    <StructLayout(LayoutKind.Sequential)>
    Private Structure MINMAXINFO
        Public ptReserved As POINT
        Public ptMaxSize As POINT
        Public ptMaxPosition As POINT
        Public ptMinTrackSize As POINT
        Public ptMaxTrackSize As POINT
    End Structure

    <StructLayout(LayoutKind.Sequential, CharSet:=CharSet.Auto)>
    Private Structure MONITORINFO
        Public cbSize As Integer
        Public rcMonitor As RECT
        Public rcWork As RECT
        Public dwFlags As Integer
    End Structure

    <StructLayout(LayoutKind.Sequential)>
    Private Structure RECT
        Public Left As Integer
        Public Top As Integer
        Public Right As Integer
        Public Bottom As Integer
    End Structure

    <StructLayout(LayoutKind.Sequential)>
    Private Structure LASTINPUTINFO
        Public cbSize As UInteger
        Public dwTime As UInteger
    End Structure

    <DllImport("user32.dll")>
    Private Shared Function GetLastInputInfo(ByRef plii As LASTINPUTINFO) As Boolean
    End Function

    ''' <summary>Returns the elapsed system user inactivity duration via Win32 GetLastInputInfo.</summary>
    Private Shared Function GetSystemIdleDuration() As TimeSpan
        Try
            Dim lii As New LASTINPUTINFO With {
                .cbSize = CUInt(Marshal.SizeOf(GetType(LASTINPUTINFO)))
            }
            If GetLastInputInfo(lii) Then
                Dim elapsedMs As UInteger = CUInt(Environment.TickCount) - lii.dwTime
                Return TimeSpan.FromMilliseconds(elapsedMs)
            End If
        Catch
        End Try
        Return TimeSpan.Zero
    End Function

    Private Const WM_GETMINMAXINFO As Integer = &H24
    Private Const WM_QUERYENDSESSION As Integer = &H11
    Private Const WM_ENDSESSION As Integer = &H16
    Private Const WM_SYSCOMMAND As Integer = &H112
    Private Const SC_SIZE As Integer = &HF000
    Private Const MONITOR_DEFAULTTONEAREST As Integer = 2

    <DllImport("kernel32.dll", SetLastError:=True)>
    Private Shared Function SetProcessShutdownParameters(dwLevel As UInteger, dwFlags As UInteger) As Boolean
    End Function

    <DllImport("user32.dll")>
    Private Shared Function MonitorFromWindow(handle As IntPtr, flags As Integer) As IntPtr
    End Function

    <DllImport("user32.dll", CharSet:=CharSet.Auto)>
    Private Shared Function GetMonitorInfo(hMonitor As IntPtr, ByRef lpmi As MONITORINFO) As Boolean
    End Function

    <DllImport("user32.dll")>
    Private Shared Function SendMessage(hWnd As IntPtr, msg As Integer, wParam As IntPtr, lParam As IntPtr) As IntPtr
    End Function

    <DllImport("user32.dll", CharSet:=CharSet.Unicode, SetLastError:=True)>
    Private Shared Function ShutdownBlockReasonCreate(hWnd As IntPtr, <MarshalAs(UnmanagedType.LPWStr)> pwszReason As String) As Boolean
    End Function

    <DllImport("user32.dll", SetLastError:=True)>
    Private Shared Function ShutdownBlockReasonDestroy(hWnd As IntPtr) As Boolean
    End Function

    Protected Overrides Sub OnSourceInitialized(e As EventArgs)
        MyBase.OnSourceInitialized(e)
        Dim handle = New WindowInteropHelper(Me).Handle
        Dim source = HwndSource.FromHwnd(handle)
        source?.AddHook(AddressOf WindowProc)
        ' Request high shutdown notification priority so HidaChat is notified before SMB/network services tear down (TASK-0142).
        Try
            SetProcessShutdownParameters(&H3FFUI, 0UI)
        Catch
        End Try
    End Sub

    Private Function WindowProc(hwnd As IntPtr, msg As Integer, wParam As IntPtr, lParam As IntPtr, ByRef handled As Boolean) As IntPtr
        If msg = WM_GETMINMAXINFO Then
            WmGetMinMaxInfo(hwnd, lParam)
            handled = True
        ElseIf msg = WM_QUERYENDSESSION Then
            ' Hold Windows shutdown/restart until HidaChat finishes closing WebView2 and exporting WhatsApp + accounts (TASK-0142).
            If _shutdownCompleted Then
                handled = True
                Return New IntPtr(1)
            End If
            BeginOsShutdownWithExport(hwnd)
            handled = True
            Return IntPtr.Zero
        ElseIf msg = WM_ENDSESSION Then
            If wParam <> IntPtr.Zero AndAlso Not _shutdownCompleted Then
                PrepareForShutdown(isSessionEnding:=True)
            End If
            handled = True
            Return IntPtr.Zero
        End If
        Return IntPtr.Zero
    End Function

    ''' <summary>
    ''' Limita l'ingrandimento della finestra alla Working Area dello schermo corrente per evitare di coprire la barra delle applicazioni di Windows.
    ''' </summary>
    Private Shared Sub WmGetMinMaxInfo(hwnd As IntPtr, lParam As IntPtr)
        Dim mmi As MINMAXINFO = Marshal.PtrToStructure(Of MINMAXINFO)(lParam)
        Dim monitor As IntPtr = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)
        If monitor <> IntPtr.Zero Then
            Dim monitorInfo As New MONITORINFO()
            monitorInfo.cbSize = Marshal.SizeOf(GetType(MONITORINFO))
            GetMonitorInfo(monitor, monitorInfo)

            Dim rcWorkArea As RECT = monitorInfo.rcWork
            Dim rcMonitorArea As RECT = monitorInfo.rcMonitor

            mmi.ptMaxPosition.x = Math.Abs(rcWorkArea.Left - rcMonitorArea.Left)
            mmi.ptMaxPosition.y = Math.Abs(rcWorkArea.Top - rcMonitorArea.Top)
            mmi.ptMaxSize.x = Math.Abs(rcWorkArea.Right - rcWorkArea.Left)
            mmi.ptMaxSize.y = Math.Abs(rcWorkArea.Bottom - rcWorkArea.Top)
            mmi.ptMaxTrackSize.x = mmi.ptMaxSize.x
            mmi.ptMaxTrackSize.y = mmi.ptMaxSize.y
        End If
        Marshal.StructureToPtr(mmi, lParam, False)
    End Sub

#End Region

    ''' <summary>
    ''' Caricamento iniziale dell'applicazione: caricamento impostazioni utente, verifica WebView2,
    ''' inizializzazione degli account, applicazione tema, configurazione tray icon e controllo aggiornamenti.
    ''' </summary>
    Private Async Sub MainWindow_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded
        Try
            ' 1. Carica le impostazioni utente dal file JSON
            Await _settingsController.LoadSettingsAsync()

            ' Configure TsnetManager credentials, one-time auth key cleanup, and automatic proxy tab reload on enrollment (TODO #60, TASK-0146)
            TsnetManager.Instance.AuthKeyProvider = Function() _settingsController.TsnetAuthKey
            TsnetManager.Instance.OnEnrollmentCompletedAsync = Async Function()
                Await _settingsController.ClearTsnetAuthKeyAfterEnrollmentAsync()
                If _accountManager IsNot Nothing AndAlso Application.Current IsNot Nothing Then
                    Await Application.Current.Dispatcher.InvokeAsync(Async Function()
                        For Each acc In _accountManager.Accounts.Where(Function(a) a.PlatformDefinition.RequiresLocalProxy AndAlso a.TailscaleIntegration).ToList()
                            Try
                                acc.ResetTailscaleErrorSuppression()
                                Await acc.ReloadAsync(forceUpdateProxy:=True)
                            Catch exReload As Exception
                                AppLogger.LogApp($"[TsnetManager] Auto-reload after enrollment failed for account {acc.Id}: {exReload.Message}")
                            End Try
                        Next
                    End Function)
                End If
            End Function
            
            ' 2. Verifica che il runtime Microsoft Edge WebView2 sia installato nel sistema
            If Not CheckWebView2Installed() Then
                MessageBox.Show(
                    "Il runtime WebView2 non è installato." & vbCrLf & vbCrLf &
                    "Scaricalo da: https://developer.microsoft.com/microsoft-edge/webview2/" & vbCrLf & vbCrLf &
                    "Oppure esegui lo script di installazione: .\install_webview2.bat",
                    "WebView2 mancante",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error
                )
                Application.Current.Shutdown()
                Return
            End If

            ' 3. Inizializza l'AccountManager ed effettua il caricamento degli account
            Await _accountManager.LoadAccountsAsync()
            
            ' 4. Applica il tema WPF (Scuro/Chiaro) in base alle impostazioni caricate
            Await ApplyWpfThemeAsync()

            ' 4b. Apply startup Application Lock before rendering WebView2 tabs if enabled (TASK-0048)
            UpdateAppLockTitleBarState()
            If AppLockPolicy.ShouldLockOnStartup(_settingsController.AppLockEnabled, _settingsController.AppLockOnStartup, _settingsController.AppLockHash) Then
                LockApplication()
            End If
            
            ' 5. Configura l'icona nell'area di notifica (System Tray)
            ConfigureSystemTray()
            
            ' 6. Collega l'elenco account alla barra delle schede orizzontale
            AccountsList.ItemsSource = _accountManager.Accounts
            UpdateAddAccountButtonState()
            HookAccountEvents()
            
            ' 7. Istanzia e configura i controlli WebView2 per gli account
            PopulateWebViews()
            
            ' 8. Registra i listener per i cambiamenti di proprietà nelle impostazioni e negli account
            AddHandler _settingsController.PropertyChanged, AddressOf OnSettingsPropertyChanged
            AddHandler _accountManager.PropertyChanged, AddressOf OnAccountManagerPropertyChanged
            
            ' 9. Configura il routing dei click sulle notifiche Toast di Windows
            ConfigureToastNotifications()
            
            ' 10. Verifica in background la disponibilità di aggiornamenti all'avvio
            Dim ignore = UpdateChecker.CheckForUpdatesAsync(_settingsController, _accountManager)
            
            ' 11. Configura il timer di scadenza per la modalità Non Disturbare (TODO #47)
            _dndTimer = New System.Windows.Threading.DispatcherTimer With {
                .Interval = TimeSpan.FromSeconds(5)
            }
            AddHandler _dndTimer.Tick, AddressOf CheckDndExpiry
            _dndTimer.Start()
            UpdateDndState()
            UpdatePrivacyModeState()

            ' 12. Configura il timer periodico per l'ibernazione delle schede inattive (TODO #50)
            _hibernationTimer = New System.Windows.Threading.DispatcherTimer With {
                .Interval = TimeSpan.FromSeconds(60)
            }
            AddHandler _hibernationTimer.Tick, AddressOf CheckTabHibernationTick
            _hibernationTimer.Start()

            ' 13. Configure inactivity timer for automatic Application Lock (TASK-0048)
            _appLockIdleTimer = New System.Windows.Threading.DispatcherTimer With {
                .Interval = TimeSpan.FromSeconds(5)
            }
            AddHandler _appLockIdleTimer.Tick, AddressOf CheckAppLockIdleTick
            _appLockIdleTimer.Start()

            ' Profiles are copied only after confirmed browser exit; no periodic live sync.

            UpdateOnlineIndicator()
            UpdateMuteActiveTabState()
            CheckNetworkDriveWarning()
            VersionText.Text = "v" & Constants.AppVersion
        Catch ex As Exception
            Debug.WriteLine($"MainWindow_Loaded error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.MainWindow_Loaded", ex)
            MessageBox.Show("Errore durante l'avvio dell'applicazione: " & ex.Message, "HidaChat", MessageBoxButton.OK, MessageBoxImage.Error)
        End Try
    End Sub

    ''' <summary>
    ''' Inizializza l'icona nell'area di notifica di Windows (System Tray) con menu contestuale.
    ''' </summary>
    Private Sub ConfigureSystemTray()
        _trayIcon = New System.Windows.Forms.NotifyIcon()
        UpdateTrayIconImage()
        _trayIcon.Text = "HidaChat"
        _trayIcon.Visible = True
        
        ' Il doppio click sulla tray icon alterna la visibilità della finestra
        AddHandler _trayIcon.DoubleClick, Sub()
            ToggleWindow()
        End Sub

        ' Menu contestuale tasto destro
        Dim contextMenu As New System.Windows.Forms.ContextMenuStrip()
        contextMenu.Items.Add("Toggle Window", Nothing, Sub() ToggleWindow())
        contextMenu.Items.Add("About", Nothing, Sub() OpenAboutWindow())
        contextMenu.Items.Add("-")
        contextMenu.Items.Add("Exit", Nothing, Sub() ExitApplication())
        
        _trayIcon.ContextMenuStrip = contextMenu
    End Sub

    ''' <summary>
    ''' Aggiorna l'immagine dell'icona nella tray (mostra l'icona con pallino di notifica se sono presenti notifiche non lette).
    ''' </summary>
    Private Sub UpdateTrayIconImage()
        If _trayIcon Is Nothing Then Return
        Try
            Dim iconName = If(_accountManager.HasAnyNotification, "icon_notification.ico", "icon.ico")
            Dim iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "images", iconName)
            If File.Exists(iconPath) Then
                _trayIcon.Icon = New System.Drawing.Icon(iconPath)
            End If
        Catch ex As Exception
            Debug.WriteLine($"Failed to update tray icon image: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Alterna lo stato di visibilità della finestra principale (nascondi/mostra e porta in primo piano).
    ''' </summary>
    Private Sub ToggleWindow()
        If Me.Visibility = Visibility.Visible Then
            Me.Hide()
        Else
            ShowWindow()
        End If
    End Sub

    ''' <summary>
    ''' Mostra e porta in primo piano la finestra principale senza nasconderla se è già visibile.
    ''' </summary>
    Public Sub ShowWindow()
        If Me.Visibility <> Visibility.Visible Then
            Me.Show()
        End If
        If Me.WindowState = WindowState.Minimized Then
            Me.WindowState = WindowState.Normal
        End If
        Me.Activate()
        Me.Focus()
    End Sub

    ''' <summary>
    ''' Verifica se l'applicazione è in esecuzione su un'unità di rete o percorso UNC e mostra un avviso esplicativo (TODO #73).
    ''' </summary>
    Private Sub CheckNetworkDriveWarning()
        Try
            If _settingsController.SuppressNetworkDriveWarning Then Return

            Dim baseDir = AppDomain.CurrentDomain.BaseDirectory
            If String.IsNullOrWhiteSpace(baseDir) Then Return

            Dim isNetwork = NetworkProfileSync.IsRunningOnNetwork

            If isNetwork Then
                Dim loc = _settingsController.Localizations
                Dim title = If(loc IsNot Nothing, loc.Get("network_drive_warning_title"), "Network Drive Detected")

                Dim msg As String
                Dim icon As MessageBoxImage
                If _settingsController.EnableNetworkProfileStaging Then
                    icon = MessageBoxImage.Information
                    msg = If(loc IsNot Nothing,
                        loc.Get("network_drive_staging_info", New Dictionary(Of String, String) From {{"path", baseDir}}),
                        $"HidaChat is running from a network drive ({baseDir})." & vbCrLf & vbCrLf &
                        "Local Session Staging is ACTIVE: your chat sessions and login data are handled on local disk and synchronized to the network share on exit to prevent WebView2 session loss.")
                Else
                    icon = MessageBoxImage.Warning
                    msg = If(loc IsNot Nothing,
                        loc.Get("network_drive_warning_msg", New Dictionary(Of String, String) From {{"path", baseDir}}),
                        $"HidaChat is running from a network drive ({baseDir})." & vbCrLf & vbCrLf &
                        "Warning: Microsoft WebView2 does not support storing browser profiles on network drives or SMB shares. This frequently causes WhatsApp Web to lose its session or disconnect on restart." & vbCrLf & vbCrLf &
                        "It is strongly recommended to run HidaChat from a local drive (e.g. C:\HidaChat).")
                End If

                MessageBox.Show(msg, title, MessageBoxButton.OK, icon)
                _settingsController.SuppressNetworkDriveWarning = True
                Dim ignoreTask = _settingsController.FlushNowAsync()
            End If
        Catch ex As Exception
            Debug.WriteLine($"CheckNetworkDriveWarning error: {ex.Message}")
        End Try
    End Sub


    Private _isShuttingDown As Boolean = False
    Private _shutdownCompleted As Boolean = False
    Private _osShutdownBlockRegistered As Boolean = False
    Private _osShutdownHwnd As IntPtr = IntPtr.Zero
    Private _shutdownTask As Task(Of Boolean)

    Private Sub UpdateOsShutdownBlockReason(reason As String)
        If _osShutdownHwnd = IntPtr.Zero OrElse String.IsNullOrWhiteSpace(reason) Then Return
        Try
            _osShutdownBlockRegistered = ShutdownBlockReasonCreate(_osShutdownHwnd, reason)
        Catch
        End Try
    End Sub

    Private Sub ClearOsShutdownBlockReason()
        If _osShutdownBlockRegistered AndAlso _osShutdownHwnd <> IntPtr.Zero Then
            Try
                ShutdownBlockReasonDestroy(_osShutdownHwnd)
            Catch
            End Try
            _osShutdownBlockRegistered = False
        End If
    End Sub

    ''' <summary>
    ''' Initiated on Windows WM_QUERYENDSESSION (PC shutdown or restart).
    ''' Registers a Win32 shutdown block reason, starts full ordered shutdown + WhatsApp-first network export,
    ''' and releases the OS block and exits automatically as soon as all data are safely saved (TASK-0142).
    ''' </summary>
    Public Function HandleOsSessionEnding() As Boolean
        If _shutdownCompleted Then Return False
        Dim hwnd As IntPtr = IntPtr.Zero
        Try
            hwnd = New WindowInteropHelper(Me).Handle
        Catch
        End Try
        BeginOsShutdownWithExport(hwnd)
        Return True
    End Function

    Private Sub BeginOsShutdownWithExport(hwnd As IntPtr)
        If hwnd <> IntPtr.Zero Then
            _osShutdownHwnd = hwnd
            Dim loc = _settingsController?.Localizations
            Dim reason = If(loc IsNot Nothing,
                            loc.Get("shutdown_block_reason"),
                            "Closing chat sessions and saving WhatsApp database...")
            UpdateOsShutdownBlockReason(reason)
        End If

        If _isShuttingDown Then Return

        AppLogger.LogApp("[OS_SHUTDOWN_DETECTED] Windows shutdown/restart intercepted; starting full ordered save (WhatsApp first).")
        Dim ignore = CompleteOsShutdownAndExitAsync()
    End Sub

    Private Async Function CompleteOsShutdownAndExitAsync() As Task
        Try
            Await ShutdownAsync(exportProfiles:=True, isSessionEnding:=True)
        Catch ex As Exception
            Application.LogUnhandledException("CompleteOsShutdownAndExitAsync", ex)
        Finally
            ClearOsShutdownBlockReason()
            Try
                Application.Current?.Shutdown()
            Catch
            End Try
        End Try
    End Function

    Private Function ShutdownAsync(exportProfiles As Boolean, Optional isSessionEnding As Boolean = False) As Task(Of Boolean)
        If _shutdownTask IsNot Nothing Then Return _shutdownTask
        _isShuttingDown = True
        Me.IsEnabled = False
        _allowExit = True
        _shutdownTask = ShutdownCoreAsync(exportProfiles, isSessionEnding)
        Return _shutdownTask
    End Function

    Private Async Function ShutdownCoreAsync(exportProfiles As Boolean, Optional isSessionEnding As Boolean = False) As Task(Of Boolean)
        Dim progressDlg As ShutdownProgressDialog = Nothing
        Dim loc = _settingsController?.Localizations
        Dim waitTimeoutMs = SessionRecoveryPolicy.GetShutdownWaitTimeoutMs(isSessionEnding)

        ' Show shutdown progress dialog only on normal user-initiated exit.
        ' Avoid creating new WPF windows during Windows WM_QUERYENDSESSION / WM_ENDSESSION (TASK-0140).
        Try
            If Dispatcher.CheckAccess() Then
                If Not isSessionEnding Then
                    progressDlg = New ShutdownProgressDialog(loc)
                    progressDlg.Show()
                End If
                Me.Hide()
            End If
        Catch ex As Exception
            AppLogger.LogApp($"Shutdown.Dialog.Show error: {ex.Message}")
        End Try

        If _dndTimer IsNot Nothing Then _dndTimer.Stop()
        UpdateChecker.CancelPendingStartupRetry()
        If _hibernationTimer IsNot Nothing Then
            _hibernationTimer.Stop()
            RemoveHandler _hibernationTimer.Tick, AddressOf CheckTabHibernationTick
            _hibernationTimer = Nothing
        End If
        RemoveHandler _settingsController.PropertyChanged, AddressOf OnSettingsPropertyChanged
        RemoveHandler _accountManager.PropertyChanged, AddressOf OnAccountManagerPropertyChanged
        For Each acc In _accountManager.Accounts
            RemoveHandler acc.ProcessFailedRecoveryRequested, AddressOf OnAccountProcessFailedRecoveryRequested
            RemoveHandler acc.PropertyChanged, AddressOf OnAccountPropertyChanged
        Next

        ' Stage 1: Orderly WebView2 shutdown (flushes Chromium LevelDB/IndexedDB cleanly) and settings save.
        progressDlg?.UpdateStatus(If(loc IsNot Nothing, loc.Get("shutdown_stage_settings"), "Saving settings and account preferences..."))
        Dim closeTask = _accountManager.CloseAllWebViewsAsync(waitTimeoutMs)
        Dim saveTask = Task.WhenAll(_accountManager.SaveAccountsAsync(force:=True), _settingsController.FlushNowAsync())
        Dim tsnetTimeoutMs = If(isSessionEnding, 1000, 3000)
        Dim tsnetTask = TsnetManager.Instance.ShutdownAsync(overallTimeoutMs:=tsnetTimeoutMs)

        progressDlg?.UpdateStatus(If(loc IsNot Nothing, loc.Get("shutdown_stage_webviews"), "Closing browser sessions safely..."))
        Dim allClosed = Await closeTask
        Try
            Await saveTask
        Catch ex As Exception
            Application.LogUnhandledException("Shutdown.Save", ex)
        End Try

        ' Fase 2: Sincronizzazione profili di rete (SMB/UNC) con priorità WhatsApp-First e retry 1s su caduta rete (TASK-0142)
        If exportProfiles Then
            Dim exportCts As New Threading.CancellationTokenSource()
            progressDlg?.AttachCancelAction(Sub()
                Try
                    exportCts.Cancel()
                Catch
                End Try
            End Sub)

            Dim syncStageText = If(loc IsNot Nothing, loc.Get("shutdown_stage_network_sync"), "Saving WhatsApp and chat sessions to network folder...")
            progressDlg?.UpdateStatus(syncStageText)
            If isSessionEnding Then UpdateOsShutdownBlockReason(syncStageText)

            Try
                Await _accountManager.SyncAllProfilesToNetworkAsync(
                    isPeriodic:=False,
                    onStatusUpdate:=Sub(accName)
                        Dim args As New Dictionary(Of String, String) From {{"account", accName}}
                        Dim msg = If(loc IsNot Nothing,
                                     loc.Get("shutdown_stage_saving_account", args),
                                     $"Saving {accName} to network folder...")
                        progressDlg?.UpdateStatus(msg)
                        If isSessionEnding Then UpdateOsShutdownBlockReason(msg)
                    End Sub,
                    onNetworkRetry:=Sub(accName, attempt)
                        Dim args As New Dictionary(Of String, String) From {
                            {"account", accName},
                            {"attempt", attempt.ToString()}
                        }
                        Dim retryMsg = If(loc IsNot Nothing,
                                          loc.Get("shutdown_stage_network_retry", args),
                                          $"Network interrupted ({accName}) — data cached locally, retrying in 1s (#{attempt})...")
                        progressDlg?.UpdateStatus(retryMsg)
                        progressDlg?.ShowCancelWaitButton(True)
                        If isSessionEnding Then UpdateOsShutdownBlockReason(retryMsg)
                    End Sub,
                    cancellationToken:=exportCts.Token)
            Catch ex As Exception
                Application.LogUnhandledException("Shutdown.ColdExport", ex)
            Finally
                exportCts.Dispose()
            End Try
        Else
            ' Fallback non-export close path: retain local staging and release leases.
            For Each acc In _accountManager.Accounts
                If acc.CanReleaseNetworkLease Then NetworkProfileSync.ReleaseSessionLock(acc.Id)
            Next
        End If

        ' Fase 3: Arresto daemon tsnet e rilascio risorse di rete
        progressDlg?.UpdateStatus(If(loc IsNot Nothing, loc.Get("shutdown_stage_tsnet"), "Arresto proxy di rete e rilascio risorse..."))
        Try
            Await tsnetTask
        Catch ex As Exception
            AppLogger.LogApp($"Shutdown.Tsnet: {ex.Message}")
        End Try

        ' Flush finale di tutti i log accorpati su disco di rete
        AppLogger.FlushNow()

        If _trayIcon IsNot Nothing Then
            _trayIcon.Visible = False
            _trayIcon.Dispose()
            _trayIcon = Nothing
        End If

        Try
            ToastNotificationManagerCompat.Uninstall()
        Catch
        End Try

        ' Fase 4: Chiusura completata
        progressDlg?.UpdateStatus(If(loc IsNot Nothing, loc.Get("shutdown_stage_complete"), "Finalizzazione e chiusura..."))
        Try
            If progressDlg IsNot Nothing Then
                progressDlg.Close()
            End If
        Catch
        End Try

        _shutdownCompleted = True
        Return allClosed
    End Function

    ''' <summary>
    ''' Synchronous best-effort shutdown bridge for Windows session-ending (WM_QUERYENDSESSION) and window close.
    ''' Uses Win32 ShutdownBlockReasonCreate during OS shutdown and marshals DispatcherFrame termination onto the UI thread (TASK-0140).
    ''' </summary>
    Public Sub PrepareForShutdown(Optional isSessionEnding As Boolean = False)
        Dim hwnd As IntPtr = IntPtr.Zero
        Dim blockRegistered As Boolean = False
        If isSessionEnding Then
            Try
                hwnd = New WindowInteropHelper(Me).Handle
                If hwnd <> IntPtr.Zero Then
                    Dim loc = _settingsController?.Localizations
                    Dim reason = If(loc IsNot Nothing,
                                    loc.Get("shutdown_block_reason"),
                                    "Closing chat sessions and saving WhatsApp database...")
                    blockRegistered = ShutdownBlockReasonCreate(hwnd, reason)
                End If
            Catch
            End Try
        End If

        Try
            Dim pending = ShutdownAsync(exportProfiles:=False, isSessionEnding:=isSessionEnding)
            If pending.IsCompleted Then Return

            Dim waitBudgetMs = SessionRecoveryPolicy.GetShutdownWaitTimeoutMs(isSessionEnding) + 500
            Dim frame As New System.Windows.Threading.DispatcherFrame()
            Dim timer As New System.Windows.Threading.DispatcherTimer With {.Interval = TimeSpan.FromMilliseconds(waitBudgetMs)}
            AddHandler timer.Tick, Sub()
                timer.Stop()
                frame.Continue = False
            End Sub
            pending.ContinueWith(Sub(completed)
                Try
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, Sub() frame.Continue = False)
                Catch
                    frame.Continue = False
                End Try
            End Sub, TaskScheduler.Default)
            timer.Start()
            Try
                System.Windows.Threading.Dispatcher.PushFrame(frame)
            Finally
                timer.Stop()
            End Try
        Finally
            If blockRegistered AndAlso hwnd <> IntPtr.Zero Then
                Try
                    ShutdownBlockReasonDestroy(hwnd)
                Catch
                End Try
            End If
        End Try
    End Sub

    Private Async Sub ExitApplication()
        Try
            Await ShutdownAsync(exportProfiles:=True)
        Catch ex As Exception
            Application.LogUnhandledException("ExitApplication", ex)
        Finally
            Application.Current.Shutdown()
        End Try
    End Sub

    Public Async Function ForceExitForUpdateAsync() As Task
        If Not Await ShutdownAsync(exportProfiles:=True) Then
            Throw New IOException("Update cancelled: WebView2 has not released its profiles. Restart HidaChat manually.")
        End If

        ' Orderly shutdown and explicit exit verification of tsnetd.exe companion child process (TASK-0118)
        Try
            Await TsnetManager.Instance.ShutdownAsync(overallTimeoutMs:=3000)
            Dim tsnetExited = Await TsnetManager.Instance.WaitForProcessExitAsync(timeoutMs:=2000)
            If Not tsnetExited Then
                AppLogger.LogApp("[ForceExitForUpdateAsync] Warning: tsnetd child process did not confirm exit.")
            End If
        Catch ex As Exception
            AppLogger.LogApp($"[ForceExitForUpdateAsync] TsnetManager shutdown exception: {ex.Message}")
        End Try

        Application.ReleaseSingleInstanceMutex()
    End Function

    Public Sub ForceExitForUpdate()
        If Not Dispatcher.CheckAccess() Then
            Dispatcher.InvokeAsync(Function() ForceExitForUpdateAsync()).Task.Unwrap().GetAwaiter().GetResult()
            Return
        End If
        Dim pending = ForceExitForUpdateAsync()
        Dim frame As New System.Windows.Threading.DispatcherFrame()
        pending.ContinueWith(Sub(completed) frame.Continue = False)
        If Not pending.IsCompleted Then System.Windows.Threading.Dispatcher.PushFrame(frame)
        pending.GetAwaiter().GetResult()
    End Sub

    ''' <summary>
    ''' Intercetta la chiusura della finestra: invece di chiudere l'applicazione la nasconde nella system tray (riduzione a icona).
    ''' Se l'uscita è autorizzata, assicura il rilascio ordinato di risorse e salvataggio su disco.
    ''' </summary>
    Private Sub MainWindow_Closing(sender As Object, e As CancelEventArgs) Handles Me.Closing
        If Not _allowExit Then
            e.Cancel = True
            Me.Hide()
        Else
            PrepareForShutdown()
        End If
    End Sub

    ''' <summary>
    ''' Gestisce il trascinamento della finestra ed il doppio click per ingrandire/ripristinare dalla barra del titolo.
    ''' </summary>
    Private Sub TitleBar_MouseLeftButtonDown(sender As Object, e As MouseButtonEventArgs)
        If e.ChangedButton = MouseButton.Left AndAlso e.ClickCount = 2 Then
            ToggleMaximize()
        ElseIf e.ChangedButton = MouseButton.Left Then
            If Me.WindowState = WindowState.Normal Then
                Me.DragMove()
            End If
        End If
    End Sub

    ''' <summary>
    ''' Consente di ripristinare e trascinare fluidamente la finestra partendo dallo stato ingrandito.
    ''' </summary>
    Private Sub TitleBar_MouseMove(sender As Object, e As MouseEventArgs)
        If e.LeftButton = MouseButtonState.Pressed AndAlso Me.WindowState = WindowState.Maximized Then
            Dim mousePos = PointToScreen(e.GetPosition(Me))
            Dim percentX = e.GetPosition(Me).X / Me.ActualWidth

            Me.WindowState = WindowState.Normal

            Me.Left = mousePos.X - (Me.ActualWidth * percentX)
            Me.Top = mousePos.Y - (TitleBar.ActualHeight / 2)

            Try
                Me.DragMove()
            Catch
            End Try
        End If
    End Sub

    Private Sub BtnMinimize_Click(sender As Object, e As RoutedEventArgs)
        Me.WindowState = WindowState.Minimized
    End Sub

    Private Sub BtnMaximize_Click(sender As Object, e As RoutedEventArgs)
        ToggleMaximize()
    End Sub

    ''' <summary>
    ''' Alterna lo stato ingrandito a finestra/normale.
    ''' </summary>
    Private Sub ToggleMaximize()
        If Me.WindowState = WindowState.Maximized Then
            Me.WindowState = WindowState.Normal
        Else
            Me.WindowState = WindowState.Maximized
        End If
    End Sub

    ''' <summary>
    ''' Aggiorna l'icona del pulsante ingrandisci/ripristina e lo stile dei bordi in base allo stato della finestra.
    ''' </summary>
    Private Sub MainWindow_StateChanged(sender As Object, e As EventArgs) Handles Me.StateChanged
        If Me.WindowState = WindowState.Maximized Then
            MaximizeIcon.Data = Geometry.Parse("M4,1 L11,1 L11,8 L9,8 L9,2 L4,2 Z M1,4 L8,4 L8,11 L1,11 Z")
            BtnMaximize.ToolTip = "Ripristina"
            RootBorder.BorderThickness = New Thickness(0)
            If ResizeGrip IsNot Nothing Then
                ResizeGrip.Visibility = Visibility.Collapsed
            End If
        Else
            MaximizeIcon.Data = Geometry.Parse("M1,1 L11,1 L11,11 L1,11 Z M2,2 L2,10 L10,10 L10,2 Z")
            BtnMaximize.ToolTip = "Ingrandisci"
            RootBorder.BorderThickness = New Thickness(1)
            If ResizeGrip IsNot Nothing Then
                ResizeGrip.Visibility = Visibility.Visible
            End If
        End If
    End Sub

    ''' <summary>
    ''' Gestisce il ridimensionamento della finestra tramite il grip in basso a destra.
    ''' </summary>
    Private Sub ResizeGrip_PreviewMouseLeftButtonDown(sender As Object, e As MouseButtonEventArgs)
        If e.ChangedButton = MouseButton.Left Then
            Dim handle = New WindowInteropHelper(Me).Handle
            SendMessage(handle, WM_SYSCOMMAND, New IntPtr(SC_SIZE + 8), IntPtr.Zero)
            e.Handled = True
        End If
    End Sub

    Private Sub BtnClose_Click(sender As Object, e As RoutedEventArgs)
        Me.Hide()
    End Sub

    ''' <summary>
    ''' Popola la griglia WPF istanziando e pre-caricando i controlli WebView2 per tutti gli account configurati.
    ''' Inizializza e mostra immediatamente l'account attualmente selezionato all'avvio, 
    ''' e pre-carica in background tutti gli altri account mantenendoli attivi e connessi.
    ''' </summary>
    Private Async Sub PopulateWebViews()
        Try
            WebViewsGrid.Children.Clear()

            ' 1. Individua l'account attivo/selezionato all'avvio
            Dim activeAccount = _accountManager.CurrentAccount
            If activeAccount Is Nothing AndAlso _accountManager.Accounts.Count > 0 Then
                activeAccount = _accountManager.Accounts.FirstOrDefault(Function(a) a.IsActive)
                If activeAccount Is Nothing Then
                    activeAccount = _accountManager.Accounts.First()
                    activeAccount.IsActive = True
                End If
                _accountManager.CurrentAccount = activeAccount
            End If

            ' 1b. Pre-sync all network staging profiles BEFORE the shared CoreWebView2Environment starts
            ' msedgewebview2.exe so profile folders are never locked during COLD_IMPORT (TASK-0140).
            Await _accountManager.PreSyncAllNetworkProfilesBeforeBrowserStartAsync(_settingsController)

            ' 2. Carica e mostra con massima priorità l'account selezionato
            If activeAccount IsNot Nothing Then
                Await EnsureWebViewAsync(activeAccount)
                If activeAccount.WebView IsNot Nothing Then
                    activeAccount.WebView.Margin = New Thickness(0)
                    Panel.SetZIndex(activeAccount.WebView, 10)
                    activeAccount.WebView.Focus()
                End If
            End If

            ' 3. Pre-carica in background tutti gli altri account configurati in modo scaglionato
            Dim otherAccounts = _accountManager.Accounts.Where(Function(a) activeAccount Is Nothing OrElse a.Id <> activeAccount.Id).ToList()
            If otherAccounts.Count > 0 Then
                PreloadOtherAccountsAsync(otherAccounts)
            End If
        Catch ex As Exception
            Debug.WriteLine($"PopulateWebViews error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.PopulateWebViews", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Pre-carica in background gli altri account in modo scaglionato (Staggered Preload) per non intasare CPU, RAM e banda all'avvio.
    ''' </summary>
    Private Async Sub PreloadOtherAccountsAsync(accountsToPreload As List(Of AppAccounts))
        Try
            ' Lascia prima il tempo all'account principale di completare il rendering iniziale
            Await Task.Delay(1500)

            For Each acc In accountsToPreload
                If _allowExit Then Return

                ' Se l'account non è ancora stato inizializzato (es. tramite switch manuale), inizializzalo
                If acc.WebView Is Nothing OrElse acc.WebView.CoreWebView2 Is Nothing Then
                    Await EnsureWebViewAsync(acc)
                    If acc.WebView IsNot Nothing AndAlso Not acc.IsActive Then
                        acc.WebView.Margin = New Thickness(-20000, 0, 20000, 0)
                        Panel.SetZIndex(acc.WebView, 0)
                    End If
                End If

                ' Pausa tra un account e il successivo per distribuire il carico I/O e CPU
                Await Task.Delay(1500)
            Next
        Catch ex As Exception
            Debug.WriteLine($"PreloadOtherAccountsAsync error: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Assicura che l'istanza WebView2 per l'account sia creata, aggiunta alla griglia ed inizializzata.
    ''' In caso di crash pregresso o stato invalidato, attiva il ripristino automatico (Auto-Recovery).
    ''' </summary>
    Private Async Function EnsureWebViewAsync(account As AppAccounts) As Task
        If account Is Nothing OrElse _isShuttingDown Then Return
        Dim pendingRecreation As Task = Nothing
        If _recreationTasks.TryGetValue(account.Id, pendingRecreation) AndAlso Not pendingRecreation.IsCompleted Then
            Await pendingRecreation
            Return
        End If

        Dim needsRecreation As Boolean = (account.WebView Is Nothing OrElse account.IsCrashed)
        If Not needsRecreation AndAlso account.WebView IsNot Nothing Then
            Try
                ' Verifica preventiva della validità del CoreWebView2 (non deve sollevare eccezioni di processo terminato)
                If account.WebView.CoreWebView2 IsNot Nothing Then
                    Dim dummy = account.WebView.CoreWebView2.Source
                End If
            Catch
                needsRecreation = True
            End Try
        End If

        If needsRecreation Then
            Await RecreateAccountWebViewAsync(account)
            Return
        End If

        If account.WebView.CoreWebView2 Is Nothing Then
            Await account.SetupWebViewAsync(_settingsController, AddressOf OnAccountNotificationChanged)
        End If
    End Function

    ''' <summary>
    ''' Ricrea da zero il controllo WebView2 per un account in seguito a un crash del processo browser (Auto-Recovery trasparente).
    ''' </summary>
    Public Function RecreateAccountWebViewAsync(account As AppAccounts) As Task
        If account Is Nothing OrElse _isShuttingDown Then Return Task.CompletedTask
        Dim pending As Task = Nothing
        If _recreationTasks.TryGetValue(account.Id, pending) AndAlso Not pending.IsCompleted Then Return pending
        Dim operation = RecreateAccountWebViewCoreAsync(account)
        _recreationTasks(account.Id) = operation
        Return operation
    End Function

    Private Async Function RecreateAccountWebViewCoreAsync(account As AppAccounts) As Task
        If Not Await account.CloseWebViewAsync() Then
            account.IsCrashed = True
            Throw New IOException("Previous WebView2 process still owns the profile. No profile reset was performed.")
        End If
        If _isShuttingDown OrElse Not _accountManager.Accounts.Contains(account) Then Return

        account.IsCrashed = False

        ' 2. Creazione del nuovo controllo WebView2 WPF
        Dim newWv As New WebView2()
        newWv.HorizontalAlignment = HorizontalAlignment.Stretch
        newWv.VerticalAlignment = VerticalAlignment.Stretch
        
        Dim isDark = _settingsController.IsDarkThemeEffective
        newWv.DefaultBackgroundColor = If(isDark, System.Drawing.Color.FromArgb(17, 27, 33), System.Drawing.Color.FromArgb(240, 242, 245))
        newWv.Visibility = Visibility.Visible

        If account.IsActive Then
            newWv.Margin = New Thickness(0)
            Panel.SetZIndex(newWv, 10)
        Else
            newWv.Margin = New Thickness(-20000, 0, 20000, 0)
            Panel.SetZIndex(newWv, 0)
        End If

        WebViewsGrid.Children.Add(newWv)
        account.WebView = newWv

        ' 3. Re-inizializzazione completa dell'ambiente e navigazione
        Await account.SetupWebViewAsync(_settingsController, AddressOf OnAccountNotificationChanged)

        If account.IsActive AndAlso account.WebView IsNot Nothing Then
            Try
                account.WebView.UpdateLayout()
                account.WebView.Focus()
            Catch
            End Try
        End If
    End Function

    ''' <summary>
    ''' Gestisce l'evento di richiesta Auto-Recovery sollevato dall'account a seguito di un crash irreversibile del browser WebView2.
    ''' </summary>
    Private Async Sub OnAccountProcessFailedRecoveryRequested(sender As Object, e As Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedEventArgs)
        Try
            Dim acc = TryCast(sender, AppAccounts)
            If acc IsNot Nothing Then
                Debug.WriteLine($"[MainWindow] Received ProcessFailed recovery request for account {acc.Id} ({acc.Name}) - Kind: {e.ProcessFailedKind}")
                Await RecreateAccountWebViewAsync(acc)
            End If
        Catch ex As Exception
            Debug.WriteLine($"[MainWindow] Error in OnAccountProcessFailedRecoveryRequested: {ex.Message}")
            Application.LogUnhandledException("MainWindow.OnAccountProcessFailedRecoveryRequested", ex)
        End Try
    End Sub

    Private Sub OnAccountNotificationChanged(accountId As String, hasNotification As Boolean)
        _accountManager.HandleNotificationStateChanged(accountId, hasNotification)
    End Sub

    ''' <summary>
    ''' Evento generato dal click su una scheda account per passare alla vista dell'account corrispondente.
    ''' </summary>
    Private Async Sub AccountTab_Click(sender As Object, e As RoutedEventArgs)
        Dim clickedAccountId As String = Nothing
        Dim switchException As Exception = Nothing
        Try
            Dim btn = CType(sender, Button)
            clickedAccountId = btn.Tag?.ToString()
            If Not String.IsNullOrEmpty(clickedAccountId) Then
                Await SwitchToAccountAsync(clickedAccountId)
            End If
        Catch ex As Exception
            switchException = ex
        End Try

        If switchException IsNot Nothing Then
            Debug.WriteLine($"AccountTab_Click error: {switchException.Message}")
            ' In caso di errore imprevisto, tenta il recupero trasparente dell'account prima di mostrare qualsiasi pop-up
            Dim recoverySuccess As Boolean = False
            If Not String.IsNullOrEmpty(clickedAccountId) Then
                Dim targetAcc = _accountManager.Accounts.FirstOrDefault(Function(a) a.Id = clickedAccountId)
                If targetAcc IsNot Nothing Then
                    Try
                        Await RecreateAccountWebViewAsync(targetAcc)
                        Await SwitchToAccountAsync(clickedAccountId)
                        recoverySuccess = True
                    Catch recEx As Exception
                        Debug.WriteLine($"AccountTab_Click recovery failed: {recEx.Message}")
                    End Try
                End If
            End If
            If Not recoverySuccess Then
                Dim errMsg = If(_settingsController?.Localizations IsNot Nothing, _settingsController.Localizations.Get("account_switch_error"), "Errore nel cambio account: ") & switchException.Message
                Dim errTitle = If(_settingsController?.Localizations IsNot Nothing, _settingsController.Localizations.Get("dialog_title_error"), "Errore")
                MessageBox.Show(errMsg, errTitle, MessageBoxButton.OK, MessageBoxImage.Error)
            End If
        End If
    End Sub

    ''' <summary>
    ''' Consente la rinomina rapida dell'account dal menu contestuale della scheda.
    ''' </summary>
    Private Async Sub AccountTabRename_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim menuItem = CType(sender, MenuItem)
            Dim contextMenu = CType(menuItem.Parent, ContextMenu)
            Dim btn = CType(contextMenu.PlacementTarget, Button)
            Dim acc = CType(btn.DataContext, AppAccounts)

            Dim newName = Microsoft.VisualBasic.Interaction.InputBox("Enter new name:", "Rename Account", acc.Name)
            If Not String.IsNullOrWhiteSpace(newName) Then
                Await _accountManager.UpdateAccountNameAsync(acc.Id, newName.Trim())
            End If
        Catch ex As Exception
            Debug.WriteLine($"AccountTabRename_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTabRename_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Dynamically localizes and updates enabled state of account tab context menu items when opened.
    ''' </summary>
    Private Sub AccountTab_ContextMenuOpened(sender As Object, e As RoutedEventArgs)
        Try
            Dim cm = TryCast(sender, ContextMenu)
            If cm IsNot Nothing Then
                Dim loc = _settingsController?.Localizations
                Dim btn = TryCast(cm.PlacementTarget, Button)
                Dim acc = TryCast(btn?.DataContext, AppAccounts)
                Dim accIndex = If(acc IsNot Nothing AndAlso _accountManager IsNot Nothing, _accountManager.GetAccountIndex(acc.Id), -1)
                Dim accCount = If(_accountManager?.Accounts IsNot Nothing, _accountManager.Accounts.Count, 0)
                For Each item In cm.Items
                    Dim mi = TryCast(item, MenuItem)
                    If mi IsNot Nothing Then
                        Dim tagStr = mi.Tag?.ToString()
                        If tagStr = "mute_toggle" Then
                            If loc IsNot Nothing Then
                                If acc IsNot Nothing AndAlso acc.IsMuted Then
                                    mi.Header = loc.Get("account_unmute_tab")
                                Else
                                    mi.Header = loc.Get("account_mute_tab")
                                End If
                            End If
                        ElseIf tagStr = "copy_link" Then
                            If loc IsNot Nothing Then mi.Header = loc.Get("account_copy_link")
                        ElseIf tagStr = "move_left" Then
                            If loc IsNot Nothing Then mi.Header = loc.Get("account_move_left")
                            mi.IsEnabled = AccountLoadSafetyPolicy.CanMoveAccount(accIndex, accCount, -1)
                        ElseIf tagStr = "move_right" Then
                            If loc IsNot Nothing Then mi.Header = loc.Get("account_move_right")
                            mi.IsEnabled = AccountLoadSafetyPolicy.CanMoveAccount(accIndex, accCount, 1)
                        ElseIf tagStr = "rename" Then
                            If loc IsNot Nothing Then mi.Header = loc.Get("rename")
                        ElseIf tagStr = "clean_cache" Then
                            If loc IsNot Nothing Then mi.Header = loc.Get("account_clean_cache")
                        ElseIf tagStr = "repair_tab" Then
                            If loc IsNot Nothing Then mi.Header = loc.Get("account_repair_tab")
                        End If
                    End If
                Next
            End If
        Catch ex As Exception
            Debug.WriteLine($"AccountTab_ContextMenuOpened error: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Moves the selected account tab one position to the left without reloading its WebView2 session (TASK-0143).
    ''' </summary>
    Private Async Sub AccountTabMoveLeft_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim menuItem = TryCast(sender, MenuItem)
            Dim contextMenu = TryCast(menuItem?.Parent, ContextMenu)
            Dim btn = TryCast(contextMenu?.PlacementTarget, Button)
            Dim acc = TryCast(btn?.DataContext, AppAccounts)
            If acc IsNot Nothing AndAlso _accountManager IsNot Nothing Then
                Await _accountManager.MoveAccountByOffsetAsync(acc.Id, -1)
            End If
        Catch ex As Exception
            Debug.WriteLine($"AccountTabMoveLeft_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTabMoveLeft_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Moves the selected account tab one position to the right without reloading its WebView2 session (TASK-0143).
    ''' </summary>
    Private Async Sub AccountTabMoveRight_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim menuItem = TryCast(sender, MenuItem)
            Dim contextMenu = TryCast(menuItem?.Parent, ContextMenu)
            Dim btn = TryCast(contextMenu?.PlacementTarget, Button)
            Dim acc = TryCast(btn?.DataContext, AppAccounts)
            If acc IsNot Nothing AndAlso _accountManager IsNot Nothing Then
                Await _accountManager.MoveAccountByOffsetAsync(acc.Id, 1)
            End If
        Catch ex As Exception
            Debug.WriteLine($"AccountTabMoveRight_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTabMoveRight_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Records the drag start position on an account tab button to initiate drag-and-drop tab reordering (TASK-0143).
    ''' </summary>
    Private Sub AccountTab_PreviewMouseLeftButtonDown(sender As Object, e As MouseButtonEventArgs)
        _tabDragSourceAccountId = Nothing
        If _accountManager?.Accounts Is Nothing OrElse _accountManager.Accounts.Count < 2 Then Return

        ' Do not initiate a tab drag when clicking directly on the nested media/mute indicator button.
        Dim origSource = TryCast(e.OriginalSource, DependencyObject)
        While origSource IsNot Nothing AndAlso origSource IsNot sender
            Dim nestedBtn = TryCast(origSource, Button)
            If nestedBtn IsNot Nothing AndAlso nestedBtn.Name = "TabMediaButton" Then Return
            origSource = VisualTreeHelper.GetParent(origSource)
        End While

        Dim btn = TryCast(sender, Button)
        Dim acc = TryCast(btn?.DataContext, AppAccounts)
        If acc Is Nothing OrElse String.IsNullOrWhiteSpace(acc.Id) Then Return

        _tabDragStartPoint = e.GetPosition(Nothing)
        _tabDragSourceAccountId = acc.Id
    End Sub

    ''' <summary>
    ''' Starts a drag-and-drop operation when the user drags an account tab beyond the system drag threshold (TASK-0143).
    ''' </summary>
    Private Sub AccountTab_PreviewMouseMove(sender As Object, e As MouseEventArgs)
        If e.LeftButton <> MouseButtonState.Pressed OrElse String.IsNullOrEmpty(_tabDragSourceAccountId) Then Return
        If _accountManager?.Accounts Is Nothing OrElse _accountManager.Accounts.Count < 2 Then Return

        Dim currentPos = e.GetPosition(Nothing)
        Dim diffX = Math.Abs(currentPos.X - _tabDragStartPoint.X)
        Dim diffY = Math.Abs(currentPos.Y - _tabDragStartPoint.Y)
        If diffX < SystemParameters.MinimumHorizontalDragDistance AndAlso diffY < SystemParameters.MinimumVerticalDragDistance Then
            Return
        End If

        Dim btn = TryCast(sender, Button)
        If btn Is Nothing Then Return

        Dim dragAccountId = _tabDragSourceAccountId
        _tabDragSourceAccountId = Nothing
        Try
            Dim dragData As New DataObject(AccountTabDragFormat, dragAccountId)
            DragDrop.DoDragDrop(btn, dragData, DragDropEffects.Move)
        Catch ex As Exception
            Debug.WriteLine($"AccountTab_PreviewMouseMove drag error: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Validates drag-over target feedback for account tab reordering (TASK-0143).
    ''' </summary>
    Private Sub AccountTab_DragOver(sender As Object, e As DragEventArgs)
        If Not e.Data.GetDataPresent(AccountTabDragFormat) Then
            e.Effects = DragDropEffects.None
            Return
        End If

        Dim sourceAccountId = TryCast(e.Data.GetData(AccountTabDragFormat), String)
        Dim targetBtn = TryCast(sender, Button)
        Dim targetAcc = TryCast(targetBtn?.DataContext, AppAccounts)
        If String.IsNullOrWhiteSpace(sourceAccountId) OrElse targetAcc Is Nothing OrElse String.Equals(sourceAccountId, targetAcc.Id, StringComparison.Ordinal) Then
            e.Effects = DragDropEffects.None
        Else
            e.Effects = DragDropEffects.Move
        End If
        e.Handled = True
    End Sub

    ''' <summary>
    ''' Completes drag-and-drop reordering of an account tab onto another tab without reloading WebView2 sessions (TASK-0143).
    ''' </summary>
    Private Async Sub AccountTab_Drop(sender As Object, e As DragEventArgs)
        Try
            If Not e.Data.GetDataPresent(AccountTabDragFormat) OrElse _accountManager Is Nothing Then Return
            Dim sourceAccountId = TryCast(e.Data.GetData(AccountTabDragFormat), String)
            Dim targetBtn = TryCast(sender, Button)
            Dim targetAcc = TryCast(targetBtn?.DataContext, AppAccounts)
            If String.IsNullOrWhiteSpace(sourceAccountId) OrElse targetAcc Is Nothing Then Return

            Dim targetIndex = _accountManager.GetAccountIndex(targetAcc.Id)
            If targetIndex >= 0 Then
                Await _accountManager.MoveAccountAsync(sourceAccountId, targetIndex)
            End If
            e.Handled = True
        Catch ex As Exception
            Debug.WriteLine($"AccountTab_Drop error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTab_Drop", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Attiva o disattiva l'audio della scheda selezionata dal menu contestuale (TODO #45).
    ''' </summary>
    Private Sub AccountTabMute_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim menuItem = CType(sender, MenuItem)
            Dim contextMenu = CType(menuItem.Parent, ContextMenu)
            Dim btn = CType(contextMenu.PlacementTarget, Button)
            Dim acc = CType(btn.DataContext, AppAccounts)
            If acc IsNot Nothing Then
                acc.ToggleMute()
                UpdateMuteActiveTabState()
            End If
        Catch ex As Exception
            Debug.WriteLine($"AccountTabMute_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTabMute_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Copia negli appunti di sistema l'URL corrente della chat o della scheda selezionata (TODO #45).
    ''' </summary>
    Private Sub AccountTabCopyLink_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim menuItem = CType(sender, MenuItem)
            Dim contextMenu = CType(menuItem.Parent, ContextMenu)
            Dim btn = CType(contextMenu.PlacementTarget, Button)
            Dim acc = CType(btn.DataContext, AppAccounts)
            If acc IsNot Nothing Then
                CopyAccountLinkToClipboard(acc)
            End If
        Catch ex As Exception
            Debug.WriteLine($"AccountTabCopyLink_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTabCopyLink_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Click diretto sull'indicatore multimediale della scheda per invertire lo stato di muting senza cambiare tab (TODO #45).
    ''' </summary>
    Private Sub TabMediaButton_Click(sender As Object, e As RoutedEventArgs)
        e.Handled = True
        Try
            Dim btn = TryCast(sender, Button)
            Dim accountId = btn?.Tag?.ToString()
            If Not String.IsNullOrEmpty(accountId) Then
                Dim acc = _accountManager?.Accounts?.FirstOrDefault(Function(a) a.Id = accountId)
                If acc IsNot Nothing Then
                    acc.ToggleMute()
                    UpdateMuteActiveTabState()
                End If
            End If
        Catch ex As Exception
            Debug.WriteLine($"TabMediaButton_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.TabMediaButton_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Esegue la pulizia mirata della cache per il singolo account selezionato dal menu contestuale, preservando il login (TODO #72).
    ''' </summary>
    Private Async Sub AccountTabCleanCache_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim menuItem = CType(sender, MenuItem)
            Dim contextMenu = CType(menuItem.Parent, ContextMenu)
            Dim btn = CType(contextMenu.PlacementTarget, Button)
            Dim acc = CType(btn.DataContext, AppAccounts)
            If acc Is Nothing Then Return

            Dim loc = _settingsController?.Localizations
            Dim confirmTitle = If(loc IsNot Nothing, loc.Get("smart_clean_cache_confirm_title"), "Pulizia Cache")
            Dim confirmMsg = If(loc IsNot Nothing, loc.Get("smart_clean_cache_confirm_msg"), "Vuoi pulire la cache per questo account? Le sessioni di login e i dati personali verranno preservati.")
            If MessageBox.Show(confirmMsg, confirmTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) <> MessageBoxResult.Yes Then
                Return
            End If

            Await acc.SmartCleanCachePreservingLoginAsync()

            Dim okTitle = If(loc IsNot Nothing, loc.Get("smart_clean_cache_success_title"), "Pulizia Completata")
            Dim okMsg = If(loc IsNot Nothing, loc.Get("smart_clean_cache_success_msg"), "Pulizia cache completata con successo! Le sessioni degli account sono state preservate.")
            MessageBox.Show(okMsg, okTitle, MessageBoxButton.OK, MessageBoxImage.Information)
        Catch ex As Exception
            Debug.WriteLine($"AccountTabCleanCache_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTabCleanCache_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Ripristina lo storage locale della scheda (IndexedDB e service worker) e ricarica la pagina per risolvere schermate bianche o corruzioni dei dati.
    ''' </summary>
    Private Async Sub AccountTabRepair_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim menuItem = CType(sender, MenuItem)
            Dim contextMenu = CType(menuItem.Parent, ContextMenu)
            Dim btn = CType(contextMenu.PlacementTarget, Button)
            Dim acc = CType(btn.DataContext, AppAccounts)
            If acc Is Nothing Then Return

            Dim loc = _settingsController?.Localizations
            Dim confirmTitle = If(loc IsNot Nothing, loc.Get("account_repair_confirm_title"), "Ripara Scheda")
            Dim confirmMsg = If(loc IsNot Nothing, loc.Get("account_repair_confirm_msg"), "Questa operazione ripristinerà il database locale e la cache dei service worker della scheda, quindi ricaricherà la pagina per risolvere schermate bianche o corruzioni dei dati. Continuare?")
            If MessageBox.Show(confirmMsg, confirmTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) <> MessageBoxResult.Yes Then
                Return
            End If

            Await acc.RecoverFromCorruptedStorageAsync(showProgressDialog:=True, loc:=loc)

            Dim okTitle = If(loc IsNot Nothing, loc.Get("account_repair_success_title"), "Riparazione Completata")
            Dim okMsg = If(loc IsNot Nothing, loc.Get("account_repair_success_msg"), "Lo storage della scheda è stato riparato e la pagina è stata ricaricata.")
            MessageBox.Show(okMsg, okTitle, MessageBoxButton.OK, MessageBoxImage.Information)
        Catch ex As Exception
            Debug.WriteLine($"AccountTabRepair_Click error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.AccountTabRepair_Click", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Timer tick per sospendere le schede in background inattive e ridurre la memoria RAM (TODO #50).
    ''' </summary>
    Private Async Sub CheckTabHibernationTick(sender As Object, e As EventArgs)
        Try
            If _settingsController Is Nothing OrElse Not _settingsController.EnableTabHibernation Then Return
            Dim timeoutMinutes = _settingsController.TabHibernationMinutes
            If timeoutMinutes <= 0 Then Return

            Dim threshold = DateTime.UtcNow.AddMinutes(-timeoutMinutes)
            For Each acc In _accountManager.Accounts
                If acc IsNot _accountManager.CurrentAccount AndAlso Not acc.IsActive AndAlso acc.WebView?.CoreWebView2 IsNot Nothing Then
                    If Not acc.IsHibernated AndAlso acc.LastActiveTime <= threshold Then
                        Await acc.TryHibernateAsync()
                    End If
                End If
            Next
        Catch ex As Exception
            Debug.WriteLine($"CheckTabHibernationTick error: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Passa alla scheda account selezionata portando in primo piano la WebView2 corrispondente e spostando la precedente fuori schermo senza scaricarla.
    ''' </summary>
    Public Async Function SwitchToAccountAsync(accountId As String) As Task
        Dim prevAccount = _accountManager.CurrentAccount
        If prevAccount IsNot Nothing AndAlso prevAccount.Id = accountId Then
            prevAccount.ResumeFromHibernation()
            prevAccount.LastActiveTime = DateTime.UtcNow
            Dim sameAccNeedsRecovery As Boolean = False
            If prevAccount.WebView IsNot Nothing Then
                Try
                    prevAccount.WebView.Margin = New Thickness(0)
                    Panel.SetZIndex(prevAccount.WebView, 10)
                    prevAccount.WebView.Focus()
                Catch ex As Exception
                    Debug.WriteLine($"Error switching to same account {accountId}: {ex.Message}")
                    sameAccNeedsRecovery = True
                End Try
            End If
            If sameAccNeedsRecovery Then
                Await RecreateAccountWebViewAsync(prevAccount)
            End If
            UpdateOnlineIndicator()
            UpdateMuteActiveTabState()
            UpdateMuteActiveTabState()
            Return
        End If

        If prevAccount IsNot Nothing Then
            prevAccount.LastActiveTime = DateTime.UtcNow
        End If

        Await _accountManager.SwitchAccountAsync(accountId)

        Dim newAccount = _accountManager.CurrentAccount
        If newAccount Is Nothing Then Return

        newAccount.ResumeFromHibernation()
        newAccount.LastActiveTime = DateTime.UtcNow

        ' Sposta il controllo del precedente account fuori schermo lasciandolo attivo
        If prevAccount IsNot Nothing AndAlso prevAccount.WebView IsNot Nothing Then
            Try
                prevAccount.WebView.Margin = New Thickness(-20000, 0, 20000, 0)
                Panel.SetZIndex(prevAccount.WebView, 0)
            Catch ex As Exception
                Debug.WriteLine($"Error moving prevAccount {prevAccount.Id} offscreen: {ex.Message}")
            End Try
        End If

        ' Inizializza o ripristina se necessario e porta in primo piano il controllo WebView2 per il nuovo account
        Await EnsureWebViewAsync(newAccount)
        If newAccount.PlatformDefinition.RequiresLocalProxy AndAlso newAccount.TailscaleIntegration AndAlso String.IsNullOrEmpty(newAccount.LocalProxyUrl) Then
            Await newAccount.ReloadAsync(True)
        End If
        Dim newAccNeedsRecovery As Boolean = False
        If newAccount.WebView IsNot Nothing Then
            Try
                newAccount.WebView.Margin = New Thickness(0)
                Panel.SetZIndex(newAccount.WebView, 10)
                newAccount.WebView.UpdateLayout()
                newAccount.WebView.Focus()
            Catch ex As Exception
                Debug.WriteLine($"Error focusing newAccount {newAccount.Id}: {ex.Message}")
                newAccNeedsRecovery = True
            End Try
        End If

        If newAccNeedsRecovery Then
            Await RecreateAccountWebViewAsync(newAccount)
        End If

        UpdateOnlineIndicator()
        UpdateMuteActiveTabState()
    End Function

    ''' <summary>
    ''' Opens the modal application Settings dialog on the requested category tab.
    ''' </summary>
    Private Async Sub BtnSettings_Click(sender As Object, e As RoutedEventArgs)
        Await OpenSettingsWindowAsync("General")
    End Sub

    ''' <summary>
    ''' Opens the Settings window programmatically (optionally focusing a specific category tab).
    ''' </summary>
    Public Sub OpenSettingsWindow(Optional initialTab As String = "General")
        Dim ignore = OpenSettingsWindowAsync(initialTab)
    End Sub

    Private Async Function OpenSettingsWindowAsync(initialTab As String) As Task
        Try
            If _isAppLocked Then Return
            If _accountManager.IsDialogOpen Then Return
            _accountManager.IsDialogOpen = True
            Dim settingsWin As New SettingsWindow(_settingsController, _accountManager, initialTab)
            settingsWin.Owner = Me
            settingsWin.ShowDialog()
            _accountManager.IsDialogOpen = False

            Await ApplyWpfThemeAsync()
            UpdateAppLockTitleBarState()

            ' Reload and synchronize reverse-proxy tabs with updated network/Tailscale settings
            For Each acc In _accountManager.Accounts.Where(Function(a) a.PlatformDefinition.RequiresLocalProxy)
                Await acc.ReloadAsync(True)
            Next

            If settingsWin.RequestLockAfterClose AndAlso _settingsController.IsAppLockConfigured Then
                LockApplication()
            End If
        Catch ex As Exception
            _accountManager.IsDialogOpen = False
            MessageBox.Show(
                "Errore aprendo le impostazioni:" & vbCrLf & vbCrLf &
                ex.ToString(),
                "Errore",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            )
        End Try
    End Function

    ''' <summary>
    ''' Apre la finestra di dialogo Informazioni sull'applicazione (AboutWindow).
    ''' </summary>
    Private Sub BtnAbout_Click(sender As Object, e As RoutedEventArgs)
        OpenAboutWindow()
    End Sub

    Private Sub OpenAboutWindow()
        Try
            _accountManager.IsDialogOpen = True
            Dim aboutWin As New AboutWindow(_settingsController)
            aboutWin.Owner = Me
            aboutWin.ShowDialog()
            _accountManager.IsDialogOpen = False
        Catch ex As Exception
            _accountManager.IsDialogOpen = False
            Debug.WriteLine($"Error opening About window: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Apre la finestra di invio massivo personalizzato da file Excel/CSV per l'account attivo (WhatsApp o Telegram).
    ''' </summary>
    Private Sub BtnBulkSender_Click(sender As Object, e As RoutedEventArgs)
        Dim activeAcc = _accountManager.CurrentAccount
        If activeAcc IsNot Nothing AndAlso Not activeAcc.PlatformDefinition.SupportsBulkSender Then
            MessageBox.Show(
                "L'inviatore massivo messaggi (Bulk Sender) è supportato esclusivamente per WhatsApp e Telegram.",
                "Piattaforma Non Supportata",
                MessageBoxButton.OK,
                MessageBoxImage.Information
            )
            Return
        End If
        If activeAcc Is Nothing OrElse activeAcc.WebView Is Nothing OrElse activeAcc.WebView.CoreWebView2 Is Nothing Then
            Dim platformName = If(activeAcc IsNot Nothing, activeAcc.PlatformDefinition.DisplayName, "WhatsApp")
            MessageBox.Show(
                $"Nessuna sessione di {platformName} Web attiva o pronta." & vbCrLf &
                $"Assicurati che la scheda {platformName} sia caricata e connessa.",
                $"{platformName} Non Pronto",
                MessageBoxButton.OK,
                MessageBoxImage.Warning
            )
            Return
        End If

        Try
            _accountManager.IsDialogOpen = True
            Dim bulkWin As New BulkSenderWindow(activeAcc, _settingsController)
            bulkWin.Owner = Me
            bulkWin.ShowDialog()
            _accountManager.IsDialogOpen = False
        Catch ex As Exception
            _accountManager.IsDialogOpen = False
            Debug.WriteLine($"Error opening BulkSender window: {ex.Message}")
            MessageBox.Show(
                "Errore nell'apertura della finestra di invio massivo: " & ex.Message,
                "Errore",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            )
        End Try
    End Sub

    ''' <summary>
    ''' Aggiorna l'icona, il colore e il tooltip del pulsante di mute rapido nella barra del titolo (TODO #45).
    ''' </summary>
    Private Sub UpdateMuteActiveTabState()
        Dim curAcc = _accountManager?.CurrentAccount
        Dim loc = _settingsController?.Localizations
        Dim palette = ThemeManager.Instance.CurrentPalette
        If curAcc Is Nothing OrElse curAcc.WebView?.CoreWebView2 Is Nothing Then
            If MuteActiveTabIcon IsNot Nothing Then
                MuteActiveTabIcon.Data = Geometry.Parse("M3,9V15H7L12,20V4L7,9H3M16.5,12C16.5,10.23 15.48,8.71 14,7.97V16.02C15.48,15.28 16.5,13.76 16.5,12M14,3.23V5.29C16.89,6.15 19,8.83 19,12C19,15.17 16.89,17.85 14,18.71V20.77C18.01,19.86 21,16.28 21,12C21,7.72 18.01,4.14 14,3.23Z")
                MuteActiveTabIcon.Fill = BrushCache.GetBrush(palette.TextSecondary)
            End If
            If BtnMuteActiveTab IsNot Nothing Then
                BtnMuteActiveTab.ToolTip = If(loc IsNot Nothing, loc.Get("mute_active_tab_tooltip"), "Disattiva/Attiva audio (Ctrl+M)")
            End If
            If BtnCopyLink IsNot Nothing Then
                BtnCopyLink.ToolTip = If(loc IsNot Nothing, loc.Get("copy_chat_link_tooltip"), "Copia link chat")
            End If
            Return
        End If

        If curAcc.IsMuted Then
            If MuteActiveTabIcon IsNot Nothing Then
                MuteActiveTabIcon.Data = Geometry.Parse("M12,4L9.91,6.09L12,8.18M4.27,3L3,4.27L7.73,9H3V15H7L12,20V13.27L16.25,17.53C15.58,18.04 14.83,18.45 14,18.7V20.77C15.38,20.45 16.63,19.82 17.68,18.96L19.73,21L21,19.73L4.27,3M19,12C19,12.82 18.85,13.61 18.59,14.34L20.12,15.87C20.68,14.7 21,13.39 21,12C21,7.72 18.01,4.14 14,3.23V5.29C16.89,6.15 19,8.83 19,12M14,7.97V9.75L16.44,12.19C16.48,12.13 16.5,12.07 16.5,12C16.5,10.23 15.48,8.71 14,7.97Z")
                MuteActiveTabIcon.Fill = BrushCache.GetBrush(palette.ErrorColor)
            End If
            If BtnMuteActiveTab IsNot Nothing Then
                BtnMuteActiveTab.ToolTip = If(loc IsNot Nothing, loc.Get("account_unmute_tab"), "Attiva audio scheda") & " (Ctrl+M)"
            End If
        Else
            If MuteActiveTabIcon IsNot Nothing Then
                MuteActiveTabIcon.Data = Geometry.Parse("M3,9V15H7L12,20V4L7,9H3M16.5,12C16.5,10.23 15.48,8.71 14,7.97V16.02C15.48,15.28 16.5,13.76 16.5,12M14,3.23V5.29C16.89,6.15 19,8.83 19,12C19,15.17 16.89,17.85 14,18.71V20.77C18.01,19.86 21,16.28 21,12C21,7.72 18.01,4.14 14,3.23Z")
                MuteActiveTabIcon.Fill = If(curAcc.IsPlayingAudio, BrushCache.GetBrush(palette.Accent), BrushCache.GetBrush(palette.TextSecondary))
            End If
            If BtnMuteActiveTab IsNot Nothing Then
                BtnMuteActiveTab.ToolTip = If(loc IsNot Nothing, loc.Get("account_mute_tab"), "Disattiva audio scheda") & " (Ctrl+M)"
            End If
        End If
        If BtnCopyLink IsNot Nothing Then
            BtnCopyLink.ToolTip = If(loc IsNot Nothing, loc.Get("copy_chat_link_tooltip"), "Copia link chat")
        End If
    End Sub

    ''' <summary>
    ''' Gestisce il click sul pulsante Mute nella barra del titolo (TODO #45).
    ''' </summary>
    Private Sub BtnMuteActiveTab_Click(sender As Object, e As RoutedEventArgs)
        Dim curAcc = _accountManager?.CurrentAccount
        If curAcc IsNot Nothing Then
            curAcc.ToggleMute()
            UpdateMuteActiveTabState()
        End If
    End Sub

    ''' <summary>
    ''' Gestisce il click sul pulsante Copia Link chat nella barra del titolo (TODO #45).
    ''' </summary>
    Private Sub BtnCopyLink_Click(sender As Object, e As RoutedEventArgs)
        Dim curAcc = _accountManager?.CurrentAccount
        If curAcc IsNot Nothing Then
            CopyAccountLinkToClipboard(curAcc)
        End If
    End Sub

    ''' <summary>
    ''' Copia l'URL o il deep-link della scheda specificata negli appunti di sistema (TODO #45).
    ''' </summary>
    Private Sub CopyAccountLinkToClipboard(acc As AppAccounts)
        If acc Is Nothing Then Return
        Try
            Dim targetUrl As String = Nothing
            If acc.WebView?.CoreWebView2 IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(acc.WebView.CoreWebView2.Source) Then
                targetUrl = acc.WebView.CoreWebView2.Source
            ElseIf Not String.IsNullOrWhiteSpace(acc.ServerUrl) Then
                targetUrl = acc.ServerUrl
            Else
                targetUrl = acc.PlatformDefinition?.DefaultUrl
            End If

            If Not String.IsNullOrWhiteSpace(targetUrl) Then
                Clipboard.SetText(targetUrl)
                Dim loc = _settingsController?.Localizations
                Dim msg = If(loc IsNot Nothing, loc.Get("chat_link_copied"), "Link copiato negli appunti!")
                If _settingsController IsNot Nothing AndAlso _settingsController.ShowMessagePopup Then
                    Dim popup As New MessagePopup(acc.Id, acc.Name, msg, acc.Platform)
                    popup.Show()
                End If
            End If
        Catch ex As Exception
            Debug.WriteLine($"CopyAccountLinkToClipboard error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.CopyAccountLinkToClipboard", ex)
        End Try
    End Sub

    ''' <summary>
    ''' Reloads the current page inside the active account's WebView2 with auto-recovery and resets any suppressed Tailscale prompts.
    ''' </summary>
    Private Async Sub BtnReloadActiveTab_Click(sender As Object, e As RoutedEventArgs)
        Dim activeAcc = _accountManager.CurrentAccount
        If activeAcc IsNot Nothing Then
            Try
                activeAcc.ResetTailscaleErrorSuppression()
                If activeAcc.PlatformDefinition.RequiresLocalProxy Then
                    Await activeAcc.ReloadAsync(True)
                ElseIf activeAcc.WebView IsNot Nothing AndAlso activeAcc.WebView.CoreWebView2 IsNot Nothing AndAlso Not activeAcc.IsCrashed Then
                    activeAcc.WebView.CoreWebView2.Reload()
                Else
                    Dim ignore = EnsureWebViewAsync(activeAcc)
                End If
            Catch ex As Exception
                Debug.WriteLine($"BtnReloadActiveTab error: {ex.Message}")
                Dim ignore = RecreateAccountWebViewAsync(activeAcc)
            End Try
        End If
    End Sub

    ''' <summary>
    ''' Aggiorna lo stato del pulsante di aggiunta account nella barra delle schede.
    ''' </summary>
    Private Sub UpdateAddAccountButtonState()
        If BtnAddAccount IsNot Nothing Then
            Dim canAdd = _accountManager.CanAddAccount
            BtnAddAccount.IsEnabled = canAdd
            BtnAddAccount.Visibility = Visibility.Visible
            Dim loc = _settingsController.Localizations
            If canAdd Then
                BtnAddAccount.ToolTip = loc.Get("add_account")
            ElseIf _accountManager.HasExcessAccounts Then
                BtnAddAccount.ToolTip = loc.Get("accounts_downgrade_blocked", New Dictionary(Of String, String) From {
                    {"count", _accountManager.Accounts.Count.ToString()},
                    {"max", _accountManager.MaxAccounts.ToString()}
                })
            Else
                BtnAddAccount.ToolTip = loc.Get("max_accounts_reached", New Dictionary(Of String, String) From {
                    {"max", _accountManager.MaxAccounts.ToString()}
                })
            End If
        End If
    End Sub

    ''' <summary>
    ''' Gestisce l'evento di click sul pulsante "+" per aggiungere un nuovo account (WhatsApp o Telegram).
    ''' </summary>
    Private Sub BtnAddAccount_Click(sender As Object, e As RoutedEventArgs)
        Try
            Dim loc = _settingsController.Localizations
            If Not _accountManager.CanAddAccount Then
                Dim msg As String
                If _accountManager.HasExcessAccounts Then
                    msg = loc.Get("accounts_downgrade_blocked", New Dictionary(Of String, String) From {
                        {"count", _accountManager.Accounts.Count.ToString()},
                        {"max", _accountManager.MaxAccounts.ToString()}
                    })
                Else
                    msg = loc.Get("max_accounts_reached", New Dictionary(Of String, String) From {{"max", _accountManager.MaxAccounts.ToString()}})
                End If
                MessageBox.Show(msg, loc.Get("manage_accounts"), MessageBoxButton.OK, MessageBoxImage.Information)
                Return
            End If

            Dim menu As New ContextMenu()
            
            Dim itemWhatsApp As New MenuItem With {
                .Header = loc.Get("add_whatsapp_account")
            }
            AddHandler itemWhatsApp.Click, Async Sub()
                Try
                    Await AddAccountWithPlatformAsync("WhatsApp")
                Catch ex As Exception
                    Debug.WriteLine($"Error adding WhatsApp account: {ex.Message}")
                    Application.LogUnhandledException("MainWindow.AddWhatsAppAccount", ex)
                End Try
            End Sub

            Dim itemTelegram As New MenuItem With {
                .Header = loc.Get("add_telegram_account")
            }
            AddHandler itemTelegram.Click, Async Sub()
                Try
                    Await AddAccountWithPlatformAsync("Telegram")
                Catch ex As Exception
                    Debug.WriteLine($"Error adding Telegram account: {ex.Message}")
                    Application.LogUnhandledException("MainWindow.AddTelegramAccount", ex)
                End Try
            End Sub

            Dim itemOpenClaw As New MenuItem With {
                .Header = loc.Get("add_openclaw_account")
            }
            AddHandler itemOpenClaw.Click, Async Sub()
                Try
                    Await AddAccountWithPlatformAsync("OpenClaw")
                Catch ex As Exception
                    Debug.WriteLine($"Error adding OpenClaw account: {ex.Message}")
                    Application.LogUnhandledException("MainWindow.AddOpenClawAccount", ex)
                End Try
            End Sub

            Dim itemHermes As New MenuItem With {
                .Header = loc.Get("add_hermes_account")
            }
            AddHandler itemHermes.Click, Async Sub()
                Try
                    Await AddAccountWithPlatformAsync("Hermes")
                Catch ex As Exception
                    Debug.WriteLine($"Error adding Hermes account: {ex.Message}")
                    Application.LogUnhandledException("MainWindow.AddHermesAccount", ex)
                End Try
            End Sub

            menu.Items.Add(itemWhatsApp)
            menu.Items.Add(itemTelegram)
            menu.Items.Add(itemOpenClaw)
            Dim itemDiscord As New MenuItem With {
                .Header = loc.Get("add_discord_account")
            }
            AddHandler itemDiscord.Click, Async Sub()
                Try
                    Await AddAccountWithPlatformAsync("Discord")
                Catch ex As Exception
                    Debug.WriteLine($"Error adding Discord account: {ex.Message}")
                    Application.LogUnhandledException("MainWindow.AddDiscordAccount", ex)
                End Try
            End Sub

            menu.Items.Add(itemDiscord)
            menu.Items.Add(itemHermes)
            menu.PlacementTarget = BtnAddAccount
            menu.IsOpen = True

        Catch ex As Exception
            Debug.WriteLine($"BtnAddAccount_Click error: {ex.Message}")
            MessageBox.Show("Errore nell'aggiunta dell'account: " & ex.Message, "Errore", MessageBoxButton.OK, MessageBoxImage.Error)
        End Try
    End Sub

    Private Async Function AddAccountWithPlatformAsync(platform As String) As Task
        Try
            Dim success = Await _accountManager.AddAccountAsync(platform:=platform)
            If success Then
                Dim newAcc = _accountManager.Accounts.LastOrDefault()
                If newAcc IsNot Nothing Then
                    Await SwitchToAccountAsync(newAcc.Id)
                End If
            End If
            UpdateAddAccountButtonState()
        Catch ex As Exception
            Debug.WriteLine($"AddAccountWithPlatformAsync error: {ex.Message}")
            MessageBox.Show("Errore nell'aggiunta dell'account: " & ex.Message, "Errore", MessageBoxButton.OK, MessageBoxImage.Error)
        End Try
    End Function

    Private Async Sub OnSettingsPropertyChanged(sender As Object, e As PropertyChangedEventArgs)
        Try
            If e.PropertyName = NameOf(SettingsController.Theme) Then
                Await ApplyWpfThemeAsync()
            ElseIf e.PropertyName = NameOf(SettingsController.EnableCustomCss) OrElse e.PropertyName = NameOf(SettingsController.CustomCss) Then
                For Each acc In _accountManager.Accounts
                    Await acc.ApplyCustomCssAsync(_settingsController.CustomCss, _settingsController.EnableCustomCss)
                Next
            ElseIf e.PropertyName = NameOf(SettingsController.PrivacyModeEnabled) Then
                UpdatePrivacyModeState()
                For Each acc In _accountManager.Accounts
                    Await acc.ApplyPrivacyModeAsync(_settingsController.PrivacyModeEnabled)
                Next
            ElseIf e.PropertyName = NameOf(SettingsController.AppLockEnabled) OrElse
                   e.PropertyName = NameOf(SettingsController.AppLockHash) OrElse
                   e.PropertyName = NameOf(SettingsController.IsAppLockConfigured) Then
                UpdateAppLockTitleBarState()
                If Not _settingsController.IsAppLockConfigured AndAlso _isAppLocked Then
                    UnlockApplication()
                End If
            ElseIf e.PropertyName = NameOf(SettingsController.Language) Then
                UpdateOnlineIndicator()
                UpdateMuteActiveTabState()
                UpdateDndState()
                UpdatePrivacyModeState()
                UpdateAppLockTitleBarState()
                LocalizeAppLockOverlay()
                UpdateAddAccountButtonState()
            ElseIf e.PropertyName = NameOf(SettingsController.IsDndEnabled) OrElse e.PropertyName = NameOf(SettingsController.DndUntil) OrElse e.PropertyName = NameOf(SettingsController.DndDurationMode) OrElse e.PropertyName = NameOf(SettingsController.IsDndActive) Then
                UpdateDndState()
            End If
        Catch ex As Exception
            Debug.WriteLine($"OnSettingsPropertyChanged error: {ex.Message}")
            Application.LogUnhandledException("MainWindow.OnSettingsPropertyChanged", ex)
        End Try
    End Sub

    Private Sub OnAccountManagerPropertyChanged(sender As Object, e As PropertyChangedEventArgs)
        If e.PropertyName = NameOf(AccountManager.HasAnyNotification) Then
            UpdateTrayIconImage()
        ElseIf e.PropertyName = NameOf(AccountManager.CanAddAccount) OrElse 
               e.PropertyName = NameOf(AccountManager.MaxAccounts) OrElse 
               e.PropertyName = NameOf(AccountManager.HasExcessAccounts) OrElse 
               e.PropertyName = NameOf(AccountManager.ExcessAccountsCount) OrElse 
               e.PropertyName = NameOf(AccountManager.Accounts) Then
            UpdateAddAccountButtonState()
            HookAccountEvents()
            UpdateOnlineIndicator()
            UpdateMuteActiveTabState()
        ElseIf e.PropertyName = NameOf(AccountManager.CurrentAccount) Then
            UpdateOnlineIndicator()
            UpdateMuteActiveTabState()
            UpdateMuteActiveTabState()
        End If
    End Sub

    Private Sub HookAccountEvents()
        If _accountManager?.Accounts IsNot Nothing Then
            For Each acc In _accountManager.Accounts
                RemoveHandler acc.PropertyChanged, AddressOf OnAccountPropertyChanged
                AddHandler acc.PropertyChanged, AddressOf OnAccountPropertyChanged

                RemoveHandler acc.ProcessFailedRecoveryRequested, AddressOf OnAccountProcessFailedRecoveryRequested
                AddHandler acc.ProcessFailedRecoveryRequested, AddressOf OnAccountProcessFailedRecoveryRequested
            Next
        End If
    End Sub

    Private Sub OnAccountPropertyChanged(sender As Object, e As PropertyChangedEventArgs)
        If e.PropertyName = NameOf(AppAccounts.IsContactOnline) OrElse
           e.PropertyName = NameOf(AppAccounts.ContactOnlineStatusText) OrElse
           e.PropertyName = NameOf(AppAccounts.OnlineStatusDisplay) Then
            Dim acc = TryCast(sender, AppAccounts)
            If acc IsNot Nothing AndAlso _accountManager?.CurrentAccount IsNot Nothing AndAlso acc.Id = _accountManager.CurrentAccount.Id Then
                UpdateOnlineIndicator()
            UpdateMuteActiveTabState()
            End If
        ElseIf e.PropertyName = NameOf(AppAccounts.IsMuted) OrElse
               e.PropertyName = NameOf(AppAccounts.IsPlayingAudio) Then
            Dim acc = TryCast(sender, AppAccounts)
            If acc IsNot Nothing AndAlso _accountManager?.CurrentAccount IsNot Nothing AndAlso acc.Id = _accountManager.CurrentAccount.Id Then
                UpdateMuteActiveTabState()
            End If
        End If
    End Sub

    ''' <summary>
    ''' Aggiorna la visibilità e il testo dell'indicatore di stato "Online" / "In linea" per il contatto attualmente aperto (TODO #42).
    ''' </summary>
    Private Sub UpdateOnlineIndicator()
        Dim current = _accountManager?.CurrentAccount
        If current IsNot Nothing AndAlso current.IsContactOnline Then
            Dim status = current.OnlineStatusDisplay
            If String.IsNullOrWhiteSpace(status) Then
                status = _settingsController.Localizations.Get("contact_online")
            End If
            Dim def = current.PlatformDefinition
            Dim palette = ThemeManager.Instance.CurrentPalette
            OnlineIndicatorBorder.Background = BrushCache.GetBrush(If(def.Platform = ChatPlatform.Telegram, palette.InfoSubtle, palette.SuccessSubtle))
            OnlineDot.Fill = def.ThemeBrush
            OnlineStatusText.Foreground = def.ThemeBrush
            OnlineIndicatorBorder.Visibility = Visibility.Visible
        Else
            OnlineIndicatorBorder.Visibility = Visibility.Collapsed
        End If
    End Sub

    ''' <summary>
    ''' Verifica la presenza del runtime Microsoft Edge WebView2 nel sistema.
    ''' </summary>
    Private Shared Function CheckWebView2Installed() As Boolean
        Try
            Dim ver = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString()
            Return Not String.IsNullOrEmpty(ver)
        Catch
            Return False
        End Try
    End Function

    ''' <summary>
    ''' Applies the active Fluent theme (Light/Dark/System) via ThemeManager and synchronizes WebView2 instances.
    ''' </summary>
    Private Async Function ApplyWpfThemeAsync() As Task
        Dim mode = AppThemeMode.System
        Select Case _settingsController.Theme
            Case "Dark"
                mode = AppThemeMode.Dark
            Case "Light"
                mode = AppThemeMode.Light
        End Select
        ThemeManager.Instance.SetTheme(mode, persist:=False)

        Dim isDark = _settingsController.IsDarkThemeEffective
        Dim bgColor = If(isDark, System.Drawing.Color.FromArgb(15, 23, 42), System.Drawing.Color.FromArgb(248, 250, 252))

        ' Update theme inside each WebView2 instance (WhatsApp / Telegram / Discord)
        For Each acc In _accountManager.Accounts
            If acc.WebView IsNot Nothing Then
                acc.WebView.DefaultBackgroundColor = bgColor
            End If
            Await acc.ApplyThemeAsync(isDark)
        Next

        UpdateMuteActiveTabState()
        UpdateDndState()
        UpdatePrivacyModeState()
        UpdateAppLockTitleBarState()
    End Function

    ''' <summary>
    ''' Estrae il valore di una chiave specificata dalla stringa degli argomenti (formato "key1=val1&key2=val2").
    ''' Restituisce Nothing se la chiave non è presente o non ha un valore valido.
    ''' </summary>
    Private Shared Function ExtractArg(argument As String, key As String) As String
        If String.IsNullOrEmpty(argument) Then Return Nothing
        Dim part = argument.Split("&"c).FirstOrDefault(Function(s) s.StartsWith(key & "="))
        If part Is Nothing Then Return Nothing
        Dim idx = part.IndexOf("="c)
        Return If(idx >= 0 AndAlso idx < part.Length - 1, part.Substring(idx + 1), Nothing)
    End Function

    ''' <summary>
    ''' Configura la gestione dell'evento di click sulle notifiche Toast di Windows per ripristinare la finestra ed aprire l'account di origine.
    ''' </summary>
    Private Sub ConfigureToastNotifications()
        AddHandler ToastNotificationManagerCompat.OnActivated, Sub(toastArgs)
            Dim args = toastArgs.Argument
            If Not String.IsNullOrEmpty(args) Then
                Dim accountId = ExtractArg(args, "accountId")
                If String.IsNullOrEmpty(accountId) Then Return
                Dim notificationId = ExtractArg(args, "notificationId")
                
                ' Esegue sul thread UI il ripristino della finestra e la selezione dell'account
                Application.Current.Dispatcher.Invoke(Async Function() As Task
                    ShowWindow()
                    Await SwitchToAccountAsync(accountId)
                    
                    If Not String.IsNullOrEmpty(notificationId) Then
                        Dim acc = _accountManager.Accounts.FirstOrDefault(Function(a) a.Id = accountId)
                        If acc IsNot Nothing AndAlso acc.WebView IsNot Nothing AndAlso acc.WebView.CoreWebView2 IsNot Nothing Then
                            Try
                                Dim jsonNotifId = System.Text.Json.JsonSerializer.Serialize(notificationId)
                                Await acc.WebView.CoreWebView2.ExecuteScriptAsync($"if (window.onNotificationClicked) {{ window.onNotificationClicked({jsonNotifId}); }}")
                            Catch ex As Exception
                                Debug.WriteLine($"Failed to execute onNotificationClicked for account {acc.Id}: {ex.Message}")
                            End Try
                        End If
                    End If
                End Function)
            End If
        End Sub
    End Sub

    ' --- Privacy Mode / Anti-Snooping Blur Shield (TASK-0046) ---

    Private Async Sub BtnPrivacyMode_Click(sender As Object, e As RoutedEventArgs)
        Await TogglePrivacyModeAsync()
    End Sub

    ' --- Application Lock with PIN / Master Password (TASK-0048) ---

    Private Sub BtnAppLock_Click(sender As Object, e As RoutedEventArgs)
        LockApplication()
    End Sub

    Private Sub BtnUnlockApp_Click(sender As Object, e As RoutedEventArgs)
        TryUnlockApplication()
    End Sub

    Private Sub PwdUnlockPin_KeyDown(sender As Object, e As KeyEventArgs)
        If e.Key = Key.Enter Then
            e.Handled = True
            TryUnlockApplication()
        End If
    End Sub

    Private Sub CheckAppLockIdleTick(sender As Object, e As EventArgs)
        If _isAppLocked OrElse _settingsController Is Nothing Then Return
        If Not _settingsController.IsAppLockConfigured Then Return
        If _settingsController.AppLockIdleMinutes <= 0 Then Return

        Dim systemIdle = GetSystemIdleDuration()
        Dim sinceUnlock = DateTime.UtcNow - _lastUnlockUtc
        Dim effectiveIdle = If(sinceUnlock < systemIdle, sinceUnlock, systemIdle)

        If AppLockPolicy.ShouldLockForIdle(_settingsController.AppLockEnabled, _settingsController.AppLockIdleMinutes, _settingsController.AppLockHash, effectiveIdle) Then
            LockApplication()
        End If
    End Sub

    Private Sub UpdateAppLockTitleBarState()
        If BtnAppLock Is Nothing Then Return
        Dim isConfigured = _settingsController IsNot Nothing AndAlso _settingsController.IsAppLockConfigured
        BtnAppLock.Visibility = If(isConfigured, Visibility.Visible, Visibility.Collapsed)
        Dim loc = _settingsController?.Localizations
        BtnAppLock.ToolTip = If(loc IsNot Nothing, loc.Get("app_lock_tooltip"), "Lock Application (Ctrl+L)")
        If AppLockIcon IsNot Nothing Then
            Dim palette = ThemeManager.Instance.CurrentPalette
            AppLockIcon.Fill = BrushCache.GetBrush(palette.TextSecondary)
        End If
    End Sub

    Private Sub LocalizeAppLockOverlay()
        Dim loc = _settingsController?.Localizations
        If loc Is Nothing Then Return
        If TxtAppLockOverlayTitle IsNot Nothing Then TxtAppLockOverlayTitle.Text = loc.Get("app_lock_overlay_title")
        If TxtAppLockOverlaySubtitle IsNot Nothing Then TxtAppLockOverlaySubtitle.Text = loc.Get("app_lock_overlay_subtitle")
        If BtnUnlockApp IsNot Nothing Then BtnUnlockApp.Content = loc.Get("app_lock_unlock_btn")
    End Sub

    Private Sub SetTitleBarActionsEnabled(enabled As Boolean)
        If BtnBulkSender IsNot Nothing Then BtnBulkSender.IsEnabled = enabled
        If BtnPrivacyMode IsNot Nothing Then BtnPrivacyMode.IsEnabled = enabled
        If BtnAppLock IsNot Nothing Then BtnAppLock.IsEnabled = enabled
        If BtnDnd IsNot Nothing Then BtnDnd.IsEnabled = enabled
        If BtnMuteActiveTab IsNot Nothing Then BtnMuteActiveTab.IsEnabled = enabled
        If BtnCopyLink IsNot Nothing Then BtnCopyLink.IsEnabled = enabled
        If BtnReloadActiveTab IsNot Nothing Then BtnReloadActiveTab.IsEnabled = enabled
        If BtnAbout IsNot Nothing Then BtnAbout.IsEnabled = enabled
        If BtnSettings IsNot Nothing Then BtnSettings.IsEnabled = enabled
    End Sub

    ''' <summary>
    ''' Activates the modal Application Lock overlay, hiding and disabling WebView2 instances
    ''' (preventing Win32 HWND airspace bleed-through) until the correct PIN or password is entered.
    ''' </summary>
    Public Sub LockApplication()
        If _settingsController Is Nothing OrElse Not AppLockPolicy.CanTriggerManualLock(_settingsController.AppLockEnabled, _settingsController.AppLockHash) Then Return
        If _isAppLocked Then Return

        _isAppLocked = True
        LocalizeAppLockOverlay()

        If WebViewsGrid IsNot Nothing Then
            WebViewsGrid.IsEnabled = False
            WebViewsGrid.Visibility = Visibility.Collapsed
        End If
        If AccountsBarBorder IsNot Nothing Then
            AccountsBarBorder.IsEnabled = False
            AccountsBarBorder.Visibility = Visibility.Collapsed
        End If
        If OnlineIndicatorBorder IsNot Nothing Then
            OnlineIndicatorBorder.Visibility = Visibility.Collapsed
        End If
        SetTitleBarActionsEnabled(False)

        If TxtAppLockOverlayError IsNot Nothing Then
            TxtAppLockOverlayError.Text = String.Empty
            TxtAppLockOverlayError.Visibility = Visibility.Collapsed
        End If
        If PwdUnlockPin IsNot Nothing Then
            PwdUnlockPin.Clear()
        End If
        If AppLockOverlay IsNot Nothing Then
            AppLockOverlay.Visibility = Visibility.Visible
        End If

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, Sub()
            Try
                PwdUnlockPin?.Focus()
            Catch
            End Try
        End Sub)
    End Sub

    Private Sub TryUnlockApplication()
        If Not _isAppLocked OrElse _settingsController Is Nothing Then Return
        Dim loc = _settingsController.Localizations

        Dim nowUtc = DateTime.UtcNow
        If nowUtc < _unlockCooldownUntilUtc Then
            Dim remaining = CInt(Math.Ceiling((_unlockCooldownUntilUtc - nowUtc).TotalSeconds))
            ShowAppLockOverlayError(If(loc IsNot Nothing,
                loc.Get("app_lock_cooldown_msg", New Dictionary(Of String, String) From {{"seconds", remaining.ToString()}}),
                $"Too many failed attempts. Try again in {remaining}s."))
            Return
        End If

        Dim candidate = If(PwdUnlockPin?.Password, String.Empty)
        If AppLockPolicy.VerifySecret(candidate, _settingsController.AppLockHash) Then
            UnlockApplication()
            Return
        End If

        _failedUnlockAttempts += 1
        Dim cooldownSec = AppLockPolicy.GetCooldownSeconds(_failedUnlockAttempts)
        If cooldownSec > 0 Then
            _unlockCooldownUntilUtc = DateTime.UtcNow.AddSeconds(cooldownSec)
            ShowAppLockOverlayError(If(loc IsNot Nothing,
                loc.Get("app_lock_cooldown_msg", New Dictionary(Of String, String) From {{"seconds", cooldownSec.ToString()}}),
                $"Too many failed attempts. Try again in {cooldownSec}s."))
        Else
            ShowAppLockOverlayError(If(loc IsNot Nothing,
                loc.Get("app_lock_wrong_pin"),
                "Incorrect PIN or master password."))
        End If

        PwdUnlockPin?.Clear()
        PwdUnlockPin?.Focus()
    End Sub

    Private Sub ShowAppLockOverlayError(message As String)
        If TxtAppLockOverlayError Is Nothing Then Return
        TxtAppLockOverlayError.Text = message
        TxtAppLockOverlayError.Visibility = If(String.IsNullOrWhiteSpace(message), Visibility.Collapsed, Visibility.Visible)
    End Sub

    Private Sub UnlockApplication()
        _isAppLocked = False
        _failedUnlockAttempts = 0
        _unlockCooldownUntilUtc = DateTime.MinValue
        _lastUnlockUtc = DateTime.UtcNow

        If PwdUnlockPin IsNot Nothing Then PwdUnlockPin.Clear()
        ShowAppLockOverlayError(String.Empty)
        If AppLockOverlay IsNot Nothing Then AppLockOverlay.Visibility = Visibility.Collapsed

        If AccountsBarBorder IsNot Nothing Then
            AccountsBarBorder.Visibility = Visibility.Visible
            AccountsBarBorder.IsEnabled = True
        End If
        If WebViewsGrid IsNot Nothing Then
            WebViewsGrid.Visibility = Visibility.Visible
            WebViewsGrid.IsEnabled = True
        End If
        SetTitleBarActionsEnabled(True)
        UpdateOnlineIndicator()
        UpdateAppLockTitleBarState()

        Dim activeAcc = _accountManager?.CurrentAccount
        If activeAcc?.WebView IsNot Nothing Then
            Try
                activeAcc.WebView.Focus()
            Catch
            End Try
        End If
    End Sub

    Private Async Function TogglePrivacyModeAsync() As Task
        If _settingsController Is Nothing Then Return
        Dim nextState = Not _settingsController.PrivacyModeEnabled
        Await _settingsController.SetPrivacyModeAsync(nextState)
    End Function

    Private Sub UpdatePrivacyModeState()
        If BtnPrivacyMode Is Nothing OrElse PrivacyModeIcon Is Nothing OrElse PrivacyActiveDot Is Nothing Then Return

        Dim isPrivacy = _settingsController IsNot Nothing AndAlso _settingsController.PrivacyModeEnabled
        Dim loc = _settingsController?.Localizations
        Dim palette = ThemeManager.Instance.CurrentPalette

        PrivacyModeIcon.Data = UI.Icons.IconManager.GetGeometry(If(isPrivacy, UI.Icons.IconKey.EyeOff, UI.Icons.IconKey.Eye))
        If isPrivacy Then
            PrivacyModeIcon.Fill = BrushCache.GetBrush(palette.Accent)
            PrivacyActiveDot.Visibility = Visibility.Visible
            BtnPrivacyMode.ToolTip = If(loc IsNot Nothing, loc.Get("privacy_mode_disable_tooltip"), "Privacy Mode active — Click or press Alt+P to disable")
        Else
            PrivacyModeIcon.Fill = BrushCache.GetBrush(palette.TextSecondary)
            PrivacyActiveDot.Visibility = Visibility.Collapsed
            BtnPrivacyMode.ToolTip = If(loc IsNot Nothing, loc.Get("privacy_mode_enable_tooltip"), "Enable Privacy Mode / Blur Shield (Alt+P)")
        End If
    End Sub

    ' --- Gestione Modalità Non Disturbare / Focus Mode (TODO #47) ---

    Private Async Sub BtnDnd_Click(sender As Object, e As RoutedEventArgs)
        If _settingsController.IsDndActive Then
            ' Se è già attivo, un click rapido lo disattiva
            Await _settingsController.SetDndModeAsync("off")
            UpdateDndState()
        Else
            ' Se non è attivo, apre il menu contestuale per scegliere la durata
            If BtnDnd.ContextMenu IsNot Nothing Then
                BtnDnd.ContextMenu.PlacementTarget = BtnDnd
                BtnDnd.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
                BtnDnd.ContextMenu.IsOpen = True
            End If
        End If
    End Sub

    Private Async Sub MnuDndOption_Click(sender As Object, e As RoutedEventArgs)
        Dim mi = TryCast(sender, MenuItem)
        If mi IsNot Nothing AndAlso mi.Tag IsNot Nothing Then
            Dim mode = mi.Tag.ToString()
            Await _settingsController.SetDndModeAsync(mode)
            UpdateDndState()
        End If
    End Sub

    Private Async Sub CheckDndExpiry(sender As Object, e As EventArgs)
        If _settingsController.IsDndEnabled AndAlso _settingsController.DndUntil.HasValue Then
            If DateTime.UtcNow >= _settingsController.DndUntil.Value Then
                Await _settingsController.SetDndModeAsync("off")
                UpdateDndState()
            Else
                ' Aggiorna il tooltip con l'orario di scadenza
                BtnDnd.ToolTip = _settingsController.GetDndStatusText(_settingsController.Localizations)
            End If
        End If
    End Sub

    Private Sub UpdateDndState()
        Dim isDnd = _settingsController.IsDndActive
        Dim loc = _settingsController.Localizations
        
        Dim palette = ThemeManager.Instance.CurrentPalette
        If isDnd Then
            DndIcon.Fill = BrushCache.GetBrush(palette.ErrorColor)
            DndActiveDot.Visibility = Visibility.Visible
            BtnDnd.ToolTip = _settingsController.GetDndStatusText(loc)
        Else
            DndIcon.Fill = BrushCache.GetBrush(palette.TextSecondary)
            DndActiveDot.Visibility = Visibility.Collapsed
            BtnDnd.ToolTip = If(loc IsNot Nothing, loc.Get("dnd_mode"), "Do Not Disturb")
        End If

        ' Aggiorna i testi localizzati del menu contestuale DND
        If loc IsNot Nothing Then
            If MnuDndOff IsNot Nothing Then MnuDndOff.Header = loc.Get("dnd_off")
            If MnuDnd30m IsNot Nothing Then MnuDnd30m.Header = loc.Get("dnd_30m")
            If MnuDnd1h IsNot Nothing Then MnuDnd1h.Header = loc.Get("dnd_1h")
            If MnuDnd2h IsNot Nothing Then MnuDnd2h.Header = loc.Get("dnd_2h")
            If MnuDnd8h IsNot Nothing Then MnuDnd8h.Header = loc.Get("dnd_8h")
            If MnuDndIndefinite IsNot Nothing Then MnuDndIndefinite.Header = loc.Get("dnd_indefinite")
        End If

        ' Muta o ripristina l'audio su tutte le istanze WebView2
        If _accountManager?.Accounts IsNot Nothing Then
            For Each acc In _accountManager.Accounts
                If acc.WebView IsNot Nothing AndAlso acc.WebView.CoreWebView2 IsNot Nothing Then
                    acc.WebView.CoreWebView2.IsMuted = isDnd
                End If
            Next
        End If
    End Sub

    ''' <summary>
    ''' Gestisce le scorciatoie da tastiera globali per la finestra (switch account, ricarica, impostazioni, invio massivo).
    ''' </summary>
    Private Async Sub MainWindow_PreviewKeyDown(sender As Object, e As KeyEventArgs)
        ' Block all application shortcuts while the Application Lock overlay is active (TASK-0048)
        If _isAppLocked Then Return

        Dim isCtrl = (Keyboard.Modifiers And ModifierKeys.Control) = ModifierKeys.Control
        Dim isShift = (Keyboard.Modifiers And ModifierKeys.Shift) = ModifierKeys.Shift
        Dim isAlt = (Keyboard.Modifiers And ModifierKeys.Alt) = ModifierKeys.Alt

        ' 0. Instant Application Lock (Ctrl+L) (TASK-0048)
        If isCtrl AndAlso Not isShift AndAlso Not isAlt AndAlso e.Key = Key.L Then
            If _settingsController IsNot Nothing AndAlso AppLockPolicy.CanTriggerManualLock(_settingsController.AppLockEnabled, _settingsController.AppLockHash) Then
                e.Handled = True
                LockApplication()
                Return
            End If
        End If

        ' 1. Switch rapido account numerico (Ctrl+1, Ctrl+2, Ctrl+3 e NumPad1..3)
        If isCtrl AndAlso Not isShift AndAlso Not isAlt Then
            Dim targetIndex As Integer = -1
            If e.Key = Key.D1 OrElse e.Key = Key.NumPad1 Then
                targetIndex = 0
            ElseIf e.Key = Key.D2 OrElse e.Key = Key.NumPad2 Then
                targetIndex = 1
            ElseIf e.Key = Key.D3 OrElse e.Key = Key.NumPad3 Then
                targetIndex = 2
            End If

            If targetIndex >= 0 AndAlso _accountManager.Accounts IsNot Nothing AndAlso targetIndex < _accountManager.Accounts.Count Then
                e.Handled = True
                Dim targetAcc = _accountManager.Accounts(targetIndex)
                Await SwitchToAccountAsync(targetAcc.Id)
                Return
            End If
        End If

        ' 2. Switch circolare schede (Ctrl+Tab per avanti, Ctrl+Shift+Tab per indietro)
        If isCtrl AndAlso e.Key = Key.Tab Then
            If _accountManager.Accounts IsNot Nothing AndAlso _accountManager.Accounts.Count > 1 Then
                e.Handled = True
                Dim currentIndex = _accountManager.Accounts.IndexOf(_accountManager.CurrentAccount)
                If currentIndex < 0 Then currentIndex = 0
                Dim nextIndex As Integer
                If isShift Then
                    nextIndex = (currentIndex - 1 + _accountManager.Accounts.Count) Mod _accountManager.Accounts.Count
                Else
                    nextIndex = (currentIndex + 1) Mod _accountManager.Accounts.Count
                End If
                Dim targetAcc = _accountManager.Accounts(nextIndex)
                Await SwitchToAccountAsync(targetAcc.Id)
                Return
            End If
        End If

        ' 3. Scorciatoia aggiunta nuovo account (Ctrl+T o Ctrl+N)
        If isCtrl AndAlso Not isShift AndAlso Not isAlt AndAlso (e.Key = Key.T OrElse e.Key = Key.N) Then
            If _accountManager.CanAddAccount Then
                e.Handled = True
                BtnAddAccount_Click(BtnAddAccount, New RoutedEventArgs())
                Return
            End If
        End If

        ' 4. Ricarica scheda attiva (Ctrl+R o F5)
        If (isCtrl AndAlso e.Key = Key.R) OrElse (e.Key = Key.F5) Then
            e.Handled = True
            BtnReloadActiveTab_Click(BtnReloadActiveTab, New RoutedEventArgs())
            Return
        End If

        ' 5. Apertura Impostazioni (Ctrl + , virgola)
        If isCtrl AndAlso Not isShift AndAlso Not isAlt AndAlso (e.Key = Key.OemComma OrElse e.Key = Key.OemPeriod) Then
            e.Handled = True
            BtnSettings_Click(BtnSettings, New RoutedEventArgs())
            Return
        End If

        ' 6. Apertura Invio Massivo (Ctrl + B o Ctrl + E)
        If isCtrl AndAlso Not isShift AndAlso Not isAlt AndAlso (e.Key = Key.B OrElse e.Key = Key.E) Then
            e.Handled = True
            BtnBulkSender_Click(BtnBulkSender, New RoutedEventArgs())
            Return
        End If

        ' 7. Apertura About (F1 o Ctrl+Shift+A)
        If e.Key = Key.F1 OrElse (isCtrl AndAlso isShift AndAlso e.Key = Key.A) Then
            e.Handled = True
            OpenAboutWindow()
            Return
        End If

        ' 8. Mute / Unmute audio scheda attiva (Ctrl+M) (TODO #45)
        If isCtrl AndAlso Not isShift AndAlso Not isAlt AndAlso e.Key = Key.M Then
            e.Handled = True
            Dim curAcc = _accountManager?.CurrentAccount
            If curAcc IsNot Nothing Then
                curAcc.ToggleMute()
                UpdateMuteActiveTabState()
            End If
            Return
        End If

        ' 9. Copia link chat attiva negli appunti (Ctrl+Shift+C) (TODO #45)
        If isCtrl AndAlso isShift AndAlso Not isAlt AndAlso e.Key = Key.C Then
            e.Handled = True
            Dim curAcc = _accountManager?.CurrentAccount
            If curAcc IsNot Nothing Then
                CopyAccountLinkToClipboard(curAcc)
            End If
            Return
        End If

        ' 10. Toggle Privacy Mode / Anti-Snooping Blur Shield (Alt+P) (TASK-0046)
        Dim actualKey = If(e.Key = Key.System, e.SystemKey, e.Key)
        If isAlt AndAlso Not isCtrl AndAlso Not isShift AndAlso actualKey = Key.P Then
            e.Handled = True
            Await TogglePrivacyModeAsync()
            Return
        End If
    End Sub

End Class


