Imports System.ComponentModel
Imports System.Diagnostics
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Text.Json.Serialization
Imports System.Threading

''' <summary>
''' Gestisce il processo companion tsnetd (nodo Tailscale embedded userspace)
''' ed orchestra il reverse proxy loopback per gli account con TailscaleIntegration = True.
''' </summary>
Public Class TsnetManager
    Implements INotifyPropertyChanged

    Public Event PropertyChanged As PropertyChangedEventHandler Implements INotifyPropertyChanged.PropertyChanged

    Private Shared ReadOnly _instance As New Lazy(Of TsnetManager)(Function() New TsnetManager())
    Public Shared ReadOnly Property Instance As TsnetManager
        Get
            Return _instance.Value
        End Get
    End Property

    Public Class RouteInfo
        Public Property TargetUrl As String
        Public Property LocalPort As Integer
        Public Property InsecureSkipVerify As Boolean
        Public Property PinnedCertHash As String = ""
        Public Property CaCert As String = ""
    End Class

    Private _process As Process
    Private _processCts As CancellationTokenSource
    Private ReadOnly _ioLock As New SemaphoreSlim(1, 1)
    Private ReadOnly _routes As New Dictionary(Of String, RouteInfo)(StringComparer.OrdinalIgnoreCase)

    ''' <summary>Custom executable path for testing/simulation (TODO #81).</summary>
    Public Property CustomExecutablePath As String = ""

    ''' <summary>Custom arguments for the test/simulation executable (TODO #81).</summary>
    Public Property CustomExecutableArguments As String = ""

    Private Shared Function GetOrCreateLocalToken() As String
        Try
            Dim dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "tsnet")
            If Not Directory.Exists(dir) Then Directory.CreateDirectory(dir)
            Dim tokenFilePath = Path.Combine(dir, "local_token.txt")
            If System.IO.File.Exists(tokenFilePath) Then
                Dim tok = System.IO.File.ReadAllText(tokenFilePath).Trim()
                If Not String.IsNullOrWhiteSpace(tok) Then Return tok
            End If
            Dim newTok = Guid.NewGuid().ToString("N")
            System.IO.File.WriteAllText(tokenFilePath, newTok)
            Return newTok
        Catch
            Return Guid.NewGuid().ToString("N")
        End Try
    End Function

    ''' <summary>
    ''' Restituisce la directory di stato isolata per il nodo tsnet associata alla macchina corrente (TODO #60),
    ''' prevenendo la clonazione o sovrascrittura dell'identità del nodo su host differenti in ambiente portabile.
    ''' </summary>
    Public Shared Function GetMachineStateDir() As String
        Dim machineName = Environment.MachineName.Trim()
        Dim safeMachineName = System.Text.RegularExpressions.Regex.Replace(machineName, "[^a-zA-Z0-9_\-]", "_")
        If String.IsNullOrWhiteSpace(safeMachineName) Then safeMachineName = "default"
        Return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "tsnet", safeMachineName)
    End Function

    ''' <summary>Fornisce facoltativamente la chiave di autenticazione configurata nelle impostazioni.</summary>
    Public Property AuthKeyProvider As Func(Of String)

    ''' <summary>Azione asincrona invocata una volta completato l'enrollment (passaggio a stato Running).</summary>
    Public Property OnEnrollmentCompletedAsync As Func(Of Task)

    Private ReadOnly _localToken As String = GetOrCreateLocalToken()
    Private _pollTimer As Timer
    Private _isShuttingDown As Boolean = False

    Public ReadOnly Property LocalToken As String
        Get
            Return _localToken
        End Get
    End Property

    ''' <summary>
    ''' Returns true if the companion tsnetd process is currently active and has not exited (TASK-0118).
    ''' </summary>
    Public ReadOnly Property IsProcessRunning As Boolean
        Get
            Dim proc = _process
            If proc Is Nothing Then Return False
            Try
                Return Not proc.HasExited
            Catch
                Return False
            End Try
        End Get
    End Property

    ''' <summary>
    ''' Returns the process ID of the companion tsnetd child process, or 0 if not running (TASK-0118).
    ''' </summary>
    Public ReadOnly Property ProcessId As Integer
        Get
            Dim proc = _process
            If proc Is Nothing Then Return 0
            Try
                If Not proc.HasExited Then Return proc.Id
            Catch
            End Try
            Return 0
        End Get
    End Property

    Private _nodeState As String = "Stopped"
    Public Property NodeState As String
        Get
            Return _nodeState
        End Get
        Private Set(value As String)
            If _nodeState <> value Then
                _nodeState = value
                NotifyPropertyChanged(NameOf(NodeState))
                NotifyPropertyChanged(NameOf(IsRunning))
                NotifyPropertyChanged(NameOf(NeedsLogin))
                NotifyPropertyChanged(NameOf(StatusDescription))
            End If
        End Set
    End Property

    Private _tailnetIP As String = ""
    Public Property TailnetIP As String
        Get
            Return _tailnetIP
        End Get
        Private Set(value As String)
            If _tailnetIP <> value Then
                _tailnetIP = value
                NotifyPropertyChanged(NameOf(TailnetIP))
                NotifyPropertyChanged(NameOf(StatusDescription))
            End If
        End Set
    End Property

    Private _loginUrl As String = ""
    Public Property LoginUrl As String
        Get
            Return _loginUrl
        End Get
        Private Set(value As String)
            If _loginUrl <> value Then
                _loginUrl = value
                NotifyPropertyChanged(NameOf(LoginUrl))
            End If
        End Set
    End Property

    Public ReadOnly Property IsRunning As Boolean
        Get
            Return String.Equals(NodeState, "Running", StringComparison.OrdinalIgnoreCase)
        End Get
    End Property

    Public ReadOnly Property NeedsLogin As Boolean
        Get
            Return String.Equals(NodeState, "NeedsLogin", StringComparison.OrdinalIgnoreCase)
        End Get
    End Property

    Public ReadOnly Property StatusDescription As String
        Get
            Select Case NodeState
                Case "Running"
                    Return If(Not String.IsNullOrEmpty(TailnetIP), $"Online ({TailnetIP})", "Online")
                Case "NeedsLogin"
                    Return "Richiede autenticazione"
                Case "Starting"
                    Return "Avvio in corso..."
                Case Else
                    Return "Non attivo"
            End Select
        End Get
    End Property

    Private Sub New()
    End Sub

    ''' <summary>
    ''' Trova il percorso del binario tsnetd.exe (nella cartella dell'applicazione o nelle cartelle di sviluppo).
    ''' </summary>
    Private Function FindTsnetdExePath() As String
        Dim baseDir = AppDomain.CurrentDomain.BaseDirectory
        Dim candidate1 = Path.Combine(baseDir, "tsnetd.exe")
        If File.Exists(candidate1) Then Return candidate1

        ' Fallback ambiente di sviluppo
        Dim candidate2 = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "tsnetd", "tsnetd.exe"))
        If File.Exists(candidate2) Then Return candidate2

        Dim candidate3 = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "tsnetd.exe"))
        If File.Exists(candidate3) Then Return candidate3

        Return candidate1
    End Function

    ''' <summary>
    ''' Avvia tsnetd.exe se non è già in esecuzione.
    ''' </summary>
    Public Async Function StartAsync(Optional authKey As String = "") As Task(Of Boolean)
        Await Task.Yield()
        If _process IsNot Nothing AndAlso Not _process.HasExited Then
            Return True
        End If

        Dim exePath = If(Not String.IsNullOrWhiteSpace(CustomExecutablePath) AndAlso File.Exists(CustomExecutablePath),
                         CustomExecutablePath,
                         FindTsnetdExePath())
        If Not File.Exists(exePath) Then
            Debug.WriteLine($"[TsnetManager] tsnetd.exe not found at: {exePath}")
            NodeState = "Stopped"
            Return False
        End If

        Dim args = ""
        If Not String.IsNullOrWhiteSpace(CustomExecutablePath) AndAlso Not String.IsNullOrWhiteSpace(CustomExecutableArguments) Then
            args = CustomExecutableArguments
        Else
            Dim stateDir = GetMachineStateDir()
            Directory.CreateDirectory(stateDir)

            Dim effectiveAuthKey = authKey
            If String.IsNullOrWhiteSpace(effectiveAuthKey) AndAlso AuthKeyProvider IsNot Nothing Then
                Try
                    effectiveAuthKey = AuthKeyProvider.Invoke()
                Catch
                End Try
            End If

            args = $"-dir ""{stateDir}"" -hostname ""hidachat"""
            If Not String.IsNullOrWhiteSpace(effectiveAuthKey) Then
                args &= $" -authkey ""{effectiveAuthKey.Trim()}"""
            End If
        End If

        Dim psi As New ProcessStartInfo With {
            .FileName = exePath,
            .Arguments = args,
            .UseShellExecute = False,
            .RedirectStandardInput = True,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True,
            .StandardOutputEncoding = Encoding.UTF8,
            .StandardErrorEncoding = Encoding.UTF8
        }

        Try
            _isShuttingDown = False
            If _processCts IsNot Nothing Then
                Try
                    _processCts.Dispose()
                Catch
                End Try
            End If
            _processCts = New CancellationTokenSource()

            _process = New Process With {.StartInfo = psi, .EnableRaisingEvents = True}
            AddHandler _process.Exited, Sub()
                Debug.WriteLine("[TsnetManager] tsnetd.exe process exited.")
                If Not _isShuttingDown Then
                    NodeState = "Stopped"
                    TailnetIP = ""
                    LoginUrl = ""
                End If
            End Sub

            _process.Start()
            _process.BeginErrorReadLine()
            AddHandler _process.ErrorDataReceived, Sub(s, e)
                If Not String.IsNullOrEmpty(e.Data) Then
                    Debug.WriteLine($"[tsnetd stderr] {e.Data}")
                    AppLogger.LogApp($"[tsnetd] {e.Data}")
                End If
            End Sub

            NodeState = "Starting"
            ' Avvia immediatamente il polling dello stato in background senza bloccare il thread chiamante
            StartStatusPolling()
            Dim ignoreCheck = Task.Run(Async Function()
                Try
                    Await CheckStatusAsync()
                Catch
                End Try
            End Function)
            Return True
        Catch ex As Exception
            Debug.WriteLine($"[TsnetManager] Failed to start tsnetd: {ex.Message}")
            NodeState = "Stopped"
            Return False
        End Try
    End Function

    ''' <summary>
    ''' Avvia o reimposta il timer di polling dello stato.
    ''' </summary>
    Private Sub StartStatusPolling()
        If _pollTimer Is Nothing Then
            _pollTimer = New Timer(Async Sub(state)
                If _isShuttingDown Then Return
                If _process Is Nothing OrElse _process.HasExited Then Return

                Try
                    Await CheckStatusAsync()
                Catch ex As Exception
                    Debug.WriteLine($"[TsnetManager] Polling error: {ex.Message}")
                End Try
            End Sub, Nothing, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3))
        End If
    End Sub

    ''' <summary>
    ''' Sends a JSON command and reads the response line within a cancellable timeout covering both semaphore acquisition and I/O (TODO #81, TASK-0124).
    ''' Protects against line desynchronization by draining any stale buffered output when previous operations timed out.
    ''' </summary>
    Public Async Function SendCommandAsync(cmdJson As String,
                                          Optional timeoutMs As Integer = 5000,
                                          Optional cancellationToken As CancellationToken = Nothing,
                                          Optional ignoreProcessCts As Boolean = False) As Task(Of String)
        Dim proc = _process
        If proc Is Nothing OrElse proc.HasExited Then
            Return Nothing
        End If

        Dim procCts = If(ignoreProcessCts, Nothing, _processCts)
        Dim hasProcToken = procCts IsNot Nothing
        Dim hasCallerToken = cancellationToken.CanBeCanceled

        Using linkedCts = If(hasProcToken AndAlso hasCallerToken,
                             CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, procCts.Token),
                             If(hasProcToken,
                                CancellationTokenSource.CreateLinkedTokenSource(procCts.Token),
                                If(hasCallerToken,
                                   CancellationTokenSource.CreateLinkedTokenSource(cancellationToken),
                                   New CancellationTokenSource())))
            If timeoutMs > 0 Then
                linkedCts.CancelAfter(timeoutMs)
            End If
            Dim token = linkedCts.Token

            Dim acquired As Boolean = False
            Try
                acquired = Await _ioLock.WaitAsync(timeoutMs, token)
            Catch ex As OperationCanceledException
                Debug.WriteLine($"[TsnetManager] SendCommandAsync cancelled/timed out acquiring lock: {ex.Message}")
                Return Nothing
            Catch ex As Exception
                Debug.WriteLine($"[TsnetManager] Semaphore wait exception: {ex.Message}")
                Return Nothing
            End Try

            If Not acquired Then
                Debug.WriteLine($"[TsnetManager] SendCommandAsync timed out waiting for semaphore ({timeoutMs}ms).")
                Return Nothing
            End If

            Try
                token.ThrowIfCancellationRequested()
                proc = _process
                If proc Is Nothing OrElse proc.HasExited Then
                    Return Nothing
                End If

                Await proc.StandardInput.WriteLineAsync(cmdJson.AsMemory(), token)
                Await proc.StandardInput.FlushAsync(token)

                Dim responseLine = Await proc.StandardOutput.ReadLineAsync(token)
                Return responseLine
            Catch ex As OperationCanceledException
                Debug.WriteLine($"[TsnetManager] SendCommandAsync cancelled/timed out during I/O ({timeoutMs}ms): {ex.Message}")
                Return Nothing
            Catch ex As Exception
                Debug.WriteLine($"[TsnetManager] SendCommandAsync I/O error: {ex.Message}")
                Return Nothing
            Finally
                _ioLock.Release()
            End Try
        End Using
    End Function

    ''' <summary>
    ''' Updates internal node status and triggers completion callback when status changes to Running (TASK-0124, TASK-0146).
    ''' TailnetIP and LoginUrl are updated before NodeState so UI observers see consistent metadata.
    ''' </summary>
    Private Async Function ApplyStatusUpdateAsync(root As JsonElement) As Task
        If Not root.TryGetProperty("nodeState", Nothing) Then Return
        Dim newState = root.GetProperty("nodeState").GetString()
        Dim wasRunning = String.Equals(NodeState, "Running", StringComparison.OrdinalIgnoreCase)

        If root.TryGetProperty("tailnetIP", Nothing) Then
            TailnetIP = root.GetProperty("tailnetIP").GetString()
        End If
        If root.TryGetProperty("loginUrl", Nothing) Then
            LoginUrl = root.GetProperty("loginUrl").GetString()
        End If

        NodeState = newState
        If Not wasRunning AndAlso String.Equals(newState, "Running", StringComparison.OrdinalIgnoreCase) Then
            If OnEnrollmentCompletedAsync IsNot Nothing Then
                Try
                    Await OnEnrollmentCompletedAsync.Invoke()
                Catch ex As Exception
                    Debug.WriteLine($"[TsnetManager] Error in OnEnrollmentCompletedAsync: {ex.Message}")
                End Try
            End If
        End If
    End Function

    ''' <summary>
    ''' Stores an interleaved route response received for any account to maintain cache consistency (TASK-0124).
    ''' </summary>
    Private Sub ApplyRouteUpdate(root As JsonElement)
        If Not root.TryGetProperty("accountId", Nothing) Then Return
        Dim accId = root.GetProperty("accountId").GetString()
        If String.IsNullOrWhiteSpace(accId) Then Return
        Dim success As Boolean = False
        If root.TryGetProperty("success", Nothing) Then
            success = root.GetProperty("success").GetBoolean()
        End If
        If success AndAlso root.TryGetProperty("localPort", Nothing) Then
            Dim port = root.GetProperty("localPort").GetInt32()
            SyncLock _routes
                If _routes.ContainsKey(accId) Then
                    _routes(accId).LocalPort = port
                Else
                    _routes(accId) = New RouteInfo With {.LocalPort = port}
                End If
            End SyncLock
            Debug.WriteLine($"[TsnetManager] Updated route from interleaved response for {accId} -> 127.0.0.1:{port}")
        End If
    End Sub

    ''' <summary>
    ''' Requests tsnet node status and updates properties.
    ''' Loops over incoming lines until a status response is read, while capturing interleaved route responses (TASK-0124).
    ''' </summary>
    Public Async Function CheckStatusAsync() As Task
        Dim proc = _process
        If proc Is Nothing OrElse proc.HasExited Then Return

        Dim cmd = JsonSerializer.Serialize(New With {Key .cmd = "status"})

        Using linkedCts As New CancellationTokenSource(8000)
            Dim token = linkedCts.Token
            Dim acquired As Boolean = False
            Try
                acquired = Await _ioLock.WaitAsync(8000, token)
            Catch ex As OperationCanceledException
                Return
            Catch ex As Exception
                Debug.WriteLine($"[TsnetManager] CheckStatusAsync lock wait error: {ex.Message}")
                Return
            End Try

            If Not acquired Then Return

            Try
                proc = _process
                If proc Is Nothing OrElse proc.HasExited Then Return

                Await proc.StandardInput.WriteLineAsync(cmd.AsMemory(), token)
                Await proc.StandardInput.FlushAsync(token)

                While Not token.IsCancellationRequested
                    Dim responseLine = Await proc.StandardOutput.ReadLineAsync(token)
                    If String.IsNullOrWhiteSpace(responseLine) Then Continue While

                    Using doc = JsonDocument.Parse(responseLine)
                        Dim root = doc.RootElement
                        If root.TryGetProperty("nodeState", Nothing) Then
                            Await ApplyStatusUpdateAsync(root)
                            Return
                        ElseIf root.TryGetProperty("accountId", Nothing) Then
                            ApplyRouteUpdate(root)
                        End If
                    End Using
                End While
            Catch ex As OperationCanceledException
                Debug.WriteLine("[TsnetManager] CheckStatusAsync timed out waiting for status response.")
            Catch ex As Exception
                Debug.WriteLine($"[TsnetManager] CheckStatusAsync error: {ex.Message}")
            Finally
                _ioLock.Release()
            End Try
        End Using
    End Function

    ''' <summary>
    ''' Registers or updates a reverse proxy route for an account targeting a tailnet host.
    ''' Rigorously correlates and validates the response accountId to prevent cross-account port inversion (TASK-0124).
    ''' </summary>
    Public Async Function EnsureRouteAsync(accountId As String, targetUrl As String, Optional authKey As String = "", Optional forceUpdate As Boolean = False, Optional preferredPort As Integer = 0, Optional insecureSkipVerify As Boolean = False, Optional pinnedCertHash As String = "", Optional caCert As String = "") As Task(Of Integer)
        If String.IsNullOrWhiteSpace(accountId) OrElse String.IsNullOrWhiteSpace(targetUrl) Then
            Return 0
        End If

        Dim cleanTarget = targetUrl.Trim()

        SyncLock _routes
            If Not forceUpdate AndAlso _routes.ContainsKey(accountId) Then
                Dim existing = _routes(accountId)
                If String.Equals(existing.TargetUrl, cleanTarget, StringComparison.OrdinalIgnoreCase) AndAlso (preferredPort <= 0 OrElse existing.LocalPort = preferredPort) Then
                    Return existing.LocalPort
                End If
            End If
        End SyncLock

        If Not Await StartAsync(authKey) Then
            Return 0
        End If

        Dim payload As New Dictionary(Of String, Object) From {
            {"cmd", "add_route"},
            {"accountId", accountId},
            {"target", cleanTarget},
            {"localToken", _localToken}
        }
        If preferredPort > 0 Then
            payload("port") = preferredPort
        End If
        If insecureSkipVerify Then
            payload("insecureSkipVerify") = True
        End If
        If Not String.IsNullOrWhiteSpace(pinnedCertHash) Then
            payload("pinnedCertHash") = pinnedCertHash.Trim()
        End If
        If Not String.IsNullOrWhiteSpace(caCert) Then
            payload("caCert") = caCert.Trim()
        End If

        Dim cmd = JsonSerializer.Serialize(payload)

        Using linkedCts As New CancellationTokenSource(10000)
            Dim token = linkedCts.Token
            Dim acquired As Boolean = False
            Try
                acquired = Await _ioLock.WaitAsync(10000, token)
            Catch ex As OperationCanceledException
                Return 0
            Catch ex As Exception
                Debug.WriteLine($"[TsnetManager] EnsureRouteAsync lock wait error: {ex.Message}")
                Return 0
            End Try

            If Not acquired Then Return 0

            Try
                Dim proc = _process
                If proc Is Nothing OrElse proc.HasExited Then Return 0

                Await proc.StandardInput.WriteLineAsync(cmd.AsMemory(), token)
                Await proc.StandardInput.FlushAsync(token)

                While Not token.IsCancellationRequested
                    Dim responseLine = Await proc.StandardOutput.ReadLineAsync(token)
                    If String.IsNullOrWhiteSpace(responseLine) Then Continue While

                    Using doc = JsonDocument.Parse(responseLine)
                        Dim root = doc.RootElement
                        If root.TryGetProperty("accountId", Nothing) Then
                            Dim respAccId = root.GetProperty("accountId").GetString()
                            If String.Equals(respAccId, accountId, StringComparison.OrdinalIgnoreCase) Then
                                Dim success As Boolean = False
                                If root.TryGetProperty("success", Nothing) Then
                                    success = root.GetProperty("success").GetBoolean()
                                End If
                                If success AndAlso root.TryGetProperty("localPort", Nothing) Then
                                    Dim port = root.GetProperty("localPort").GetInt32()
                                    SyncLock _routes
                                        _routes(accountId) = New RouteInfo With {
                                            .TargetUrl = cleanTarget,
                                            .LocalPort = port,
                                            .InsecureSkipVerify = insecureSkipVerify,
                                            .PinnedCertHash = If(pinnedCertHash, ""),
                                            .CaCert = If(caCert, "")
                                        }
                                    End SyncLock
                                    Debug.WriteLine($"[TsnetManager] Registered route for {accountId} -> 127.0.0.1:{port} -> {cleanTarget}")
                                    Return port
                                Else
                                    Debug.WriteLine($"[TsnetManager] AddRoute failed for {accountId}")
                                    Return 0
                                End If
                            Else
                                ' Interleaved route response for another account: store it without attributing it to caller
                                ApplyRouteUpdate(root)
                            End If
                        ElseIf root.TryGetProperty("nodeState", Nothing) Then
                            ' Interleaved status response
                            Await ApplyStatusUpdateAsync(root)
                        End If
                    End Using
                End While
            Catch ex As OperationCanceledException
                Debug.WriteLine($"[TsnetManager] EnsureRouteAsync timed out waiting for route response for {accountId}.")
                Return 0
            Catch ex As Exception
                Debug.WriteLine($"[TsnetManager] EnsureRouteAsync error: {ex.Message}")
                Return 0
            Finally
                _ioLock.Release()
            End Try
        End Using

        Return 0
    End Function

    ''' <summary>
    ''' Rimuove una rotta registrata per un account.
    ''' </summary>
    Public Async Function RemoveRouteAsync(accountId As String) As Task
        SyncLock _routes
            If Not _routes.ContainsKey(accountId) Then Return
            _routes.Remove(accountId)
        End SyncLock

        If _process Is Nothing OrElse _process.HasExited Then Return

        Dim cmd = JsonSerializer.Serialize(New With {
            Key .cmd = "remove_route",
            Key .accountId = accountId
        })
        Await SendCommandAsync(cmd)

        Dim shouldShutdown As Boolean = False
        SyncLock _routes
            If _routes.Count = 0 Then
                shouldShutdown = True
            End If
        End SyncLock

        If shouldShutdown Then
            Await ShutdownAsync()
        End If
    End Function

    ''' <summary>
    ''' Restarts the embedded tsnetd daemon with a newly provided AuthKey and re-registers all active proxy routes (TASK-0146).
    ''' </summary>
    Public Async Function RestartWithAuthKeyAsync(authKey As String) As Task(Of Boolean)
        Dim snapshot As New List(Of KeyValuePair(Of String, RouteInfo))()
        SyncLock _routes
            For Each kvp In _routes
                snapshot.Add(New KeyValuePair(Of String, RouteInfo)(kvp.Key, New RouteInfo With {
                    .TargetUrl = kvp.Value.TargetUrl,
                    .LocalPort = kvp.Value.LocalPort,
                    .InsecureSkipVerify = kvp.Value.InsecureSkipVerify,
                    .PinnedCertHash = kvp.Value.PinnedCertHash,
                    .CaCert = kvp.Value.CaCert
                }))
            Next
        End SyncLock

        Await ShutdownAsync()

        Dim started = Await StartAsync(authKey)
        If Not started Then Return False

        For Each kvp In snapshot
            If Not String.IsNullOrWhiteSpace(kvp.Value.TargetUrl) Then
                Await EnsureRouteAsync(
                    kvp.Key,
                    kvp.Value.TargetUrl,
                    authKey:=authKey,
                    forceUpdate:=True,
                    preferredPort:=kvp.Value.LocalPort,
                    insecureSkipVerify:=kvp.Value.InsecureSkipVerify,
                    pinnedCertHash:=kvp.Value.PinnedCertHash,
                    caCert:=kvp.Value.CaCert
                )
            End If
        Next

        Await CheckStatusAsync()
        Return True
    End Function

    ''' <summary>
    ''' Waits for the companion tsnetd child process to fully exit, up to timeoutMs (TASK-0118).
    ''' If the process has not exited within the timeout, it is forcibly terminated.
    ''' Returns true if the process is confirmed terminated or was not running.
    ''' </summary>
    Public Async Function WaitForProcessExitAsync(Optional timeoutMs As Integer = 3000) As Task(Of Boolean)
        Dim proc = _process
        If proc Is Nothing Then Return True
        Try
            If proc.HasExited Then Return True
            Dim exited = Await Task.Run(Function() proc.WaitForExit(timeoutMs))
            If Not exited AndAlso Not proc.HasExited Then
                Try
                    proc.Kill(entireProcessTree:=True)
                Catch
                    Try
                        proc.Kill()
                    Catch
                    End Try
                End Try
                Return Await Task.Run(Function() proc.WaitForExit(1000))
            End If
            Return True
        Catch ex As Exception
            Debug.WriteLine($"[TsnetManager] WaitForProcessExitAsync exception: {ex.Message}")
            Return True
        End Try
    End Function

    ''' <summary>
    ''' Gracefully shuts down tsnetd with an overall deadline independent of the command channel (TODO #81, TASK-0118).
    ''' Attempts cooperative shutdown; upon timeout or unresponsiveness, closes standard input channel
    ''' and terminates the process forcibly within the overall deadline without leaving dangling reads.
    ''' </summary>
    Public Async Function ShutdownAsync(Optional overallTimeoutMs As Integer = 2000) As Task
        Dim proc = _process
        If proc Is Nothing OrElse proc.HasExited Then
            NodeState = "Stopped"
            Return
        End If

        _isShuttingDown = True
        If _pollTimer IsNot Nothing Then
            _pollTimer.Dispose()
            _pollTimer = Nothing
        End If

        Dim sw = Stopwatch.StartNew()
        Using overallCts As New CancellationTokenSource(overallTimeoutMs)
            Try
                ' 1. Abort any pending background commands (polling, routes) to immediately release _ioLock
                If _processCts IsNot Nothing Then
                    Try
                        _processCts.Cancel()
                    Catch
                    End Try
                End If

                ' 2. Reserve a small portion of the overall budget (up to 600ms) to attempt cooperative shutdown
                Dim commandBudgetMs = Math.Min(600, Math.Max(150, overallTimeoutMs \ 3))
                Using cmdCts As New CancellationTokenSource(commandBudgetMs)
                    Using linkedCmdCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token, cmdCts.Token)
                        Try
                            Dim cmd = JsonSerializer.Serialize(New With {Key .cmd = "shutdown"})
                            Await SendCommandAsync(cmd, timeoutMs:=commandBudgetMs, cancellationToken:=linkedCmdCts.Token, ignoreProcessCts:=True)
                        Catch ex As Exception
                            Debug.WriteLine($"[TsnetManager] Cooperative shutdown command exception: {ex.Message}")
                        End Try
                    End Using
                End Using

                ' 3. Close standard input channel (send EOF) to unblock the Go daemon's stdin loop
                Try
                    If Not proc.HasExited Then
                        proc.StandardInput.Close()
                    End If
                Catch
                End Try

                ' 4. Wait for the process to exit for the remaining overall budget
                Dim remainingMs = Math.Max(100, overallTimeoutMs - CInt(sw.ElapsedMilliseconds))
                Dim exited As Boolean = False
                Try
                    exited = Await Task.Run(Function() proc.WaitForExit(remainingMs))
                Catch
                End Try

                ' 5. If the daemon did not exit within the overall deadline, terminate it forcibly (TASK-0118)
                If Not exited AndAlso Not proc.HasExited Then
                    Debug.WriteLine($"[TsnetManager] tsnetd did not exit within {overallTimeoutMs}ms overall deadline; terminating forcibly...")
                    Try
                        proc.Kill(entireProcessTree:=True)
                    Catch
                        Try
                            proc.Kill()
                        Catch
                        End Try
                    End Try

                    Try
                        Await Task.Run(Function() proc.WaitForExit(1000))
                    Catch
                    End Try
                End If

            Catch ex As Exception
                Debug.WriteLine($"[TsnetManager] Shutdown exception: {ex.Message}")
                Try
                    If proc IsNot Nothing AndAlso Not proc.HasExited Then
                        proc.Kill(entireProcessTree:=True)
                    End If
                Catch
                End Try
            Finally
                Try
                    proc.CancelErrorRead()
                Catch
                End Try
                Try
                    proc.Dispose()
                Catch
                End Try
                _process = Nothing
                If _processCts IsNot Nothing Then
                    _processCts.Dispose()
                    _processCts = Nothing
                End If
                SyncLock _routes
                    _routes.Clear()
                End SyncLock
                NodeState = "Stopped"
                TailnetIP = ""
                LoginUrl = ""
            End Try
        End Using
    End Function

    ''' <summary>
    ''' Verifica la connettività verso la rete Tailscale e l'endpoint remoto (TODO #75).
    ''' Restituisce la diagnosi dettagliata (es. tsnet richiede login, tsnet fermo, nodo non raggiungibile, o client Tailscale non attivo).
    ''' </summary>
    Public Async Function CheckTailscaleConnectivityAsync(targetUrl As String, isUsingTsnet As Boolean, Optional localProxyPort As Integer = 0) As Task(Of TailscaleConnectivityStatus)
        Dim result As New TailscaleConnectivityStatus()
        Dim host = ""
        Dim port = 80

        Try
            Dim uri As Uri = Nothing
            If Uri.TryCreate(targetUrl, UriKind.Absolute, uri) Then
                host = uri.Host
                port = uri.Port
            Else
                Dim raw = targetUrl.Replace("http://", "").Replace("https://", "").Split("/"c)(0)
                If raw.Contains(":"c) Then
                    Dim parts = raw.Split(":"c)
                    host = parts(0)
                    Integer.TryParse(parts(1), port)
                Else
                    host = raw
                End If
            End If
        Catch
            host = targetUrl
        End Try

        result.Details = host

        If isUsingTsnet Then
            Try
                Await CheckStatusAsync()
            Catch
            End Try

            If String.Equals(NodeState, "NeedsLogin", StringComparison.OrdinalIgnoreCase) Then
                result.IsConnected = False
                result.StatusKey = "tailscale_tsnet_needs_login"
                result.LoginUrl = _loginUrl
                Return result
            End If

            If Not IsRunning Then
                result.IsConnected = False
                result.StatusKey = "tailscale_tsnet_stopped"
                Return result
            End If

            ' Il nodo tsnet locale è Running. Verifichiamo la raggiungibilità dell'endpoint tramite proxy o socket
            If localProxyPort > 0 Then
                Try
                    Using client As New System.Net.Http.HttpClient()
                        client.Timeout = TimeSpan.FromSeconds(3.5)
                        If Not String.IsNullOrEmpty(_localToken) Then
                            client.DefaultRequestHeaders.Add("X-HidaChat-Local-Token", _localToken)
                        End If
                        Using response = Await client.GetAsync($"http://127.0.0.1:{localProxyPort}/", System.Net.Http.HttpCompletionOption.ResponseHeadersRead)
                            Dim tlsErr As String = Nothing
                            If TlsCertificatePolicy.IsTlsProxyResponse(response.Headers, response.StatusCode, tlsErr) Then
                                result.IsConnected = False
                                result.StatusKey = "tailscale_error_tls_failure"
                                Return result
                            End If

                            Dim code = CInt(response.StatusCode)
                            If code = 502 OrElse code = 504 Then
                                result.IsConnected = False
                                result.StatusKey = "tailscale_node_unreachable"
                                Return result
                            Else
                                result.IsConnected = True
                                result.StatusKey = "tailscale_ok"
                                Return result
                            End If
                        End Using
                    End Using
                Catch exHttp As Exception
                    result.IsConnected = False
                    result.StatusKey = "tailscale_node_unreachable"
                    Return result
                End Try
            End If

            result.IsConnected = True
            result.StatusKey = "tailscale_ok"
            Return result
        Else
            ' Connessione diretta o client Tailscale nativo di sistema operativo Windows
            Dim canConnect = False
            Try
                Using tcp As New System.Net.Sockets.TcpClient()
                    Dim connectTask = tcp.ConnectAsync(host, port)
                    Dim completed = Await Task.WhenAny(connectTask, Task.Delay(3000))
                    If completed Is connectTask AndAlso tcp.Connected Then
                        canConnect = True
                    End If
                End Using
            Catch
                canConnect = False
            End Try

            If canConnect Then
                result.IsConnected = True
                result.StatusKey = "tailscale_ok"
                Return result
            End If

            ' Connessione fallita: verifica se il client Tailscale Windows è attivo nel sistema
            Dim tailscaleClientFound = False
            Try
                Dim procs = Process.GetProcessesByName("tailscale").Concat(Process.GetProcessesByName("tailscaled")).ToArray()
                If procs.Length > 0 Then
                    tailscaleClientFound = True
                End If
            Catch
            End Try

            If Not tailscaleClientFound Then
                result.IsConnected = False
                result.StatusKey = "tailscale_client_disconnected"
            Else
                result.IsConnected = False
                result.StatusKey = "tailscale_node_unreachable"
            End If

            Return result
        End If
    End Function

    Private Sub NotifyPropertyChanged(propertyName As String)
        RaiseEvent PropertyChanged(Me, New PropertyChangedEventArgs(propertyName))
    End Sub
End Class

''' <summary>
''' Stato diagnostico della connettività Tailscale (TODO #75).
''' </summary>
Public Class TailscaleConnectivityStatus
    Public Property IsConnected As Boolean = False
    Public Property StatusKey As String = ""
    Public Property Details As String = ""
    Public Property LoginUrl As String = ""
End Class
