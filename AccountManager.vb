Imports System.Threading.Tasks
Imports System.IO
Imports System.Text.Json
Imports System.ComponentModel
Imports System.Collections.ObjectModel
Imports System.Runtime.CompilerServices

''' <summary>

''' Gestisce la collezione di account WhatsApp, la selezione dell'account attivo, 
''' il caricamento/salvataggio delle preferenze su file JSON e la pulizia delle cartelle di profilo.
''' </summary>
Public Class AccountManager
    Implements INotifyPropertyChanged, IDisposable

    Public Const DefaultMaxAccounts As Integer = 5
    Public Const AbsoluteMaxAccounts As Integer = 10

    ''' <summary>
    ''' Limite massimo di account configurabili contemporaneamente (configurabile nelle impostazioni, default 5, max 10).
    ''' </summary>
    Public ReadOnly Property MaxAccounts As Integer
        Get
            If _settingsController IsNot Nothing AndAlso _settingsController.MaxAccounts > 0 Then
                Return Math.Clamp(_settingsController.MaxAccounts, 2, AbsoluteMaxAccounts)
            End If
            Return DefaultMaxAccounts
        End Get
    End Property

    ''' <summary>
    ''' Riferimento all'istanza singleton di CoreWebView2Environment condivisa da tutti gli account (TODO #103).
    ''' </summary>
    Public ReadOnly Property SharedEnvironment As Microsoft.Web.WebView2.Core.CoreWebView2Environment
        Get
            Return AppAccounts.SharedEnvironment
        End Get
    End Property

    Public Event PropertyChanged As PropertyChangedEventHandler Implements INotifyPropertyChanged.PropertyChanged

    Public Sub NotifyPropertyChanged(<CallerMemberName> Optional propertyName As String = Nothing)
        RaiseEvent PropertyChanged(Me, New PropertyChangedEventArgs(propertyName))
    End Sub

    Private ReadOnly _settingsController As SettingsController
    Private _isDirty As Boolean = False
    Private _loadFailed As Boolean = False

    ''' <summary>
    ''' Indicates whether loading or deserializing the accounts list from settings.json failed.
    ''' When True, saving accounts to disk and deleting/moving profile directories are strictly inhibited
    ''' to prevent accidental loss of valid user sessions.
    ''' </summary>
    Public ReadOnly Property LoadFailed As Boolean
        Get
            Return _loadFailed
        End Get
    End Property

    ''' <summary>
    ''' Indica se è possibile aggiungere un nuovo account (limite massimo configurato non ancora raggiunto).
    ''' In caso di downgrade, l'aggiunta di ulteriori account è bloccata finché il totale non scende sotto MaxAccounts.
    ''' </summary>
    Public ReadOnly Property CanAddAccount As Boolean
        Get
            Return _accounts IsNot Nothing AndAlso _accounts.Count < MaxAccounts
        End Get
    End Property

    ''' <summary>
    ''' Indica se il numero di account attualmente configurati supera il limite massimo impostato (stato di downgrade).
    ''' In caso di downgrade, gli account esistenti vengono preservati senza perdite, ma è bloccata l'aggiunta di ulteriori account.
    ''' </summary>
    Public ReadOnly Property HasExcessAccounts As Boolean
        Get
            Return _accounts IsNot Nothing AndAlso _accounts.Count > MaxAccounts
        End Get
    End Property

    ''' <summary>
    ''' Numero di account configurati che eccedono il limite massimo attualmente impostato.
    ''' </summary>
    Public ReadOnly Property ExcessAccountsCount As Integer
        Get
            If _accounts Is Nothing Then Return 0
            Return Math.Max(0, _accounts.Count - MaxAccounts)
        End Get
    End Property

    Private _accounts As New ObservableCollection(Of AppAccounts)()

    ''' <summary>
    ''' Collezione osservabile di tutti gli account WhatsApp configurati.
    ''' </summary>
    Public Property Accounts As ObservableCollection(Of AppAccounts)
        Get
            Return _accounts
        End Get
        Set(value As ObservableCollection(Of AppAccounts))
            _accounts = value
            _isDirty = True
            NotifyPropertyChanged()
            NotifyPropertyChanged(NameOf(CanAddAccount))
            NotifyPropertyChanged(NameOf(HasExcessAccounts))
            NotifyPropertyChanged(NameOf(ExcessAccountsCount))
        End Set
    End Property

    Private _currentAccount As AppAccounts

    ''' <summary>
    ''' Account WhatsApp attualmente selezionato e visualizzato nell'interfaccia.
    ''' </summary>
    Public Property CurrentAccount As AppAccounts
        Get
            Return _currentAccount
        End Get
        Set(value As AppAccounts)
            If _currentAccount IsNot value Then
                _currentAccount = value
                _isDirty = True
                NotifyPropertyChanged()
            End If
        End Set
    End Property

    Private _hasAnyNotification As Boolean = False

    ''' <summary>
    ''' Indica se almeno un account ha notifiche attive non lette.
    ''' </summary>
    Public Property HasAnyNotification As Boolean
        Get
            Return _hasAnyNotification
        End Get
        Set(value As Boolean)
            If _hasAnyNotification <> value Then
                _hasAnyNotification = value
                NotifyPropertyChanged()
            End If
        End Set
    End Property

    Private _isDialogOpen As Boolean = False

    ''' <summary>
    ''' Indica se una finestra di dialogo modale (es. Impostazioni) è attualmente aperta.
    ''' </summary>
    Public Property IsDialogOpen As Boolean
        Get
            Return _isDialogOpen
        End Get
        Set(value As Boolean)
            If _isDialogOpen <> value Then
                _isDialogOpen = value
                NotifyPropertyChanged()
            End If
        End Set
    End Property

    Public Sub New(settingsController As SettingsController)
        Me._settingsController = settingsController
        If _settingsController IsNot Nothing Then
            AddHandler _settingsController.PropertyChanged, AddressOf OnSettingsPropertyChanged
        End If
    End Sub

    ''' <summary>
    ''' Sincronizza lo stato di AccountManager quando cambiano le impostazioni pertinenti (es. MaxAccounts).
    ''' </summary>
    Private Sub OnSettingsPropertyChanged(sender As Object, e As PropertyChangedEventArgs)
        If String.IsNullOrEmpty(e?.PropertyName) OrElse e.PropertyName = NameOf(SettingsController.MaxAccounts) Then
            NotifyPropertyChanged(NameOf(MaxAccounts))
            NotifyPropertyChanged(NameOf(CanAddAccount))
            NotifyPropertyChanged(NameOf(HasExcessAccounts))
            NotifyPropertyChanged(NameOf(ExcessAccountsCount))
        End If
    End Sub

    ''' <summary>
    ''' Carica in modo asincrono la lista degli account salvata nelle impostazioni.
    ''' Se nessun account è memorizzato, crea un account predefinito.
    ''' </summary>
    Public Async Function LoadAccountsAsync() As Task
        ' Abilita preventivamente la compressione trasparente NTFS sulla cartella profili WebView2 (TODO #106)
        EnableNtfsCompression(AppAccounts.SharedDataDirectory)
        ' Bonifica preventiva delle cartelle e file spazzatura all'avvio (TODO #105)
        CleanWebViewJunkFolders(AppAccounts.SharedDataDirectory)
        Dim settings = Await _settingsController.ReadSettingsAsync()
        
        Dim isConfigValid = _settingsController.IsLoadedFromValidConfig
        Dim accountsListObj As Object = Nothing
        If isConfigValid AndAlso settings.TryGetValue("accounts", accountsListObj) Then
            Try
                Dim accountsJson = accountsListObj.ToString()
                Dim jsonOptions As New JsonSerializerOptions With {.PropertyNameCaseInsensitive = True}
                Dim accountsData = JsonSerializer.Deserialize(Of List(Of AppAccounts))(accountsJson, jsonOptions)
                
                If accountsData IsNot Nothing AndAlso accountsData.Count > 0 Then
                    Dim needsSave = False
                    For i As Integer = 0 To accountsData.Count - 1
                        If String.IsNullOrEmpty(accountsData(i).Id) Then
                            accountsData(i).Id = AppAccounts.GenerateId()
                            needsSave = True
                        End If
                        If String.IsNullOrEmpty(accountsData(i).Name) Then
                            accountsData(i).Name = $"Account {i + 1}"
                            needsSave = True
                        End If
                    Next

                    ' Validate and auto-heal deterministic proxy ports for platforms requiring local proxies (TASK-0124)
                    Dim usedPorts As New HashSet(Of Integer)()

                    ' Pass 1: Retain valid ports that strictly belong to their platform's assigned range [DefaultPort, DefaultPort + 99]
                    For Each acc In accountsData
                        If acc.PlatformDefinition.RequiresLocalProxy Then
                            Dim basePort = acc.PlatformDefinition.DefaultPort
                            If AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(acc.PlatformType, acc.LocalProxyPort) AndAlso Not usedPorts.Contains(acc.LocalProxyPort) Then
                                usedPorts.Add(acc.LocalProxyPort)
                            ElseIf acc.LocalProxyPort > 0 Then
                                ' Port was out-of-range, colliding, or swapped (e.g. OpenClaw with Hermes port or vice-versa)
                                AppLogger.LogApp($"[PORT_HEAL_RESET] Account '{acc.Id}' ({acc.Platform}) had invalid/swapped port {acc.LocalProxyPort}; resetting to platform range {basePort}..{basePort + 99}")
                                acc.LocalProxyPort = 0
                                needsSave = True
                            End If
                        ElseIf acc.LocalProxyPort > 0 Then
                            ' Non-proxy platform had an obsolete proxy port assigned
                            acc.LocalProxyPort = 0
                            needsSave = True
                        End If
                    Next

                    ' Pass 2: Assign deterministic ports for accounts needing one
                    For Each acc In accountsData
                        If acc.PlatformDefinition.RequiresLocalProxy Then
                            If acc.LocalProxyPort <= 0 Then
                                Dim targetPort = AccountLoadSafetyPolicy.ResolveDeterministicPort(acc.PlatformType, usedPorts)
                                acc.LocalProxyPort = targetPort
                                usedPorts.Add(targetPort)
                                needsSave = True
                            End If
                        End If
                    Next

                    ' Check for expired authentication tokens and auto-clear to prevent login loops (TASK-0126)
                    For Each acc In accountsData
                        If Not String.IsNullOrWhiteSpace(acc.AuthToken) Then
                            If LocalAuthPolicy.IsTokenExpired(acc.AuthToken) Then
                                AppLogger.LogApp($"[AUTH_TOKEN_AUTO_HEAL] Account '{acc.Id}' ({acc.Name}, {acc.Platform}) had an expired AuthToken; auto-clearing to prevent login loop.")
                                acc.AuthToken = ""
                                needsSave = True
                            End If
                        End If
                    Next

                    _accounts = New ObservableCollection(Of AppAccounts)(accountsData)

                    Debug.WriteLine($"LoadAccounts: caricati {accountsData.Count} account, needsSave={needsSave}")
                    For i As Integer = 0 To accountsData.Count - 1
                        Debug.WriteLine($"  Account[{i}]: Id='{accountsData(i).Id}', Name='{accountsData(i).Name}', ProxyPort={accountsData(i).LocalProxyPort}, IsActive={accountsData(i).IsActive}")
                    Next

                    MigrateOrphanProfile()
                    MigrateLegacyProfilesToNativeProfiles()

                    If needsSave Then
                        Await SaveAccountsAsync(force:=True)
                    End If

                    ' Do not automatically delete live unreferenced profiles based on a possibly incomplete settings list.
                    ' No filesystem cleanup before browser ownership is known.
                    ' Purge only expired (>24h) items already in _trash/ strictly off the UI thread.
                    If Not AccountLoadSafetyPolicy.ShouldInhibitCleanup(_loadFailed) Then
                        Dim sharedDirForTrash = AppAccounts.SharedDataDirectory
                        Dim ignoreExpiredTrashTask = ProfileCleanupPolicy.CleanupExpiredTrashAsync(sharedDirForTrash)
                    End If
                    
                    _currentAccount = _accounts.FirstOrDefault(Function(a) a.IsActive)
                    If _currentAccount Is Nothing AndAlso _accounts.Count > 0 Then
                        _currentAccount = _accounts.First()
                        _currentAccount.IsActive = True
                    End If
                    
                    _isDirty = False
                    NotifyPropertyChanged(NameOf(Accounts))
                    NotifyPropertyChanged(NameOf(CurrentAccount))
                    NotifyPropertyChanged(NameOf(CanAddAccount))
                    NotifyPropertyChanged(NameOf(HasExcessAccounts))
                    NotifyPropertyChanged(NameOf(ExcessAccountsCount))
                    Return
                Else
                    Throw New JsonException("Deserialized accounts data is null or empty.")
                End If
            Catch ex As Exception
                _loadFailed = True
                AppLogger.LogApp($"[ACCOUNT_LOAD_ERROR] Deserialization of accounts failed: {ex.Message}")
                Debug.WriteLine($"Error deserializing accounts: {ex.Message}")

                ' Immediately create a backup copy settings.json.bak before any other operation
                Dim backupPath As String = Nothing
                Try
                    Dim targetFile = GetSettingsFilePath()
                    backupPath = AccountLoadSafetyPolicy.CreateBackup(targetFile)
                    If Not String.IsNullOrEmpty(backupPath) Then
                        AppLogger.LogApp($"[ACCOUNT_LOAD_ERROR] Safety backup created at '{backupPath}'")
                    End If
                Catch exBak As Exception
                    AppLogger.LogApp($"[ACCOUNT_LOAD_ERROR] Failed to create settings backup: {exBak.Message}")
                End Try

                ' Display a warning/error dialog to the user reporting configuration file corruption
                NotifyAccountsCorruptedAndProtected(backupPath)
            End Try
        End If

        Await CreateDefaultAccountAsync()
    End Function

    Private Function GetSettingsFilePath() As String
        If _settingsController IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(_settingsController.SettingsFilePath) Then
            Return _settingsController.SettingsFilePath
        End If
        Dim dataPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "settings.json")
        If File.Exists(dataPath) Then Return dataPath
        Return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json")
    End Function

    ''' <summary>
    ''' Notifies the user via a modal dialog that accounts deserialization from settings.json failed,
    ''' that a safety backup (.bak) was created, and that writes and profile cleanups have been disabled
    ''' to prevent loss of existing login sessions.
    ''' </summary>
    Private Sub NotifyAccountsCorruptedAndProtected(backupPath As String)
        Try
            Dim backupFileName = If(Not String.IsNullOrWhiteSpace(backupPath), Path.GetFileName(backupPath), "settings.json.bak")
            Dim showAction As Action = Sub()
                Try
                    Dim loc = _settingsController?.Localizations
                    Dim title = If(loc IsNot Nothing, loc.Get("accounts_corrupt_title"), "Account Configuration Error")
                    Dim msg = If(loc IsNot Nothing,
                        loc.Get("accounts_corrupt_msg", New Dictionary(Of String, String) From {{"file", backupFileName}}),
                        $"The accounts configuration in 'settings.json' could not be loaded because it is corrupted or contains invalid data." & vbCrLf & vbCrLf &
                        $"A safety backup has been created as '{backupFileName}'." & vbCrLf & vbCrLf &
                        "To protect your login sessions and chat history from accidental deletion, automatic saving and profile cleanup have been disabled." & vbCrLf & vbCrLf &
                        "Please verify or restore your configuration file manually.")
                    MessageBox.Show(msg, title, MessageBoxButton.OK, MessageBoxImage.Warning)
                Catch exShow As Exception
                    Debug.WriteLine($"NotifyAccountsCorruptedAndProtected display error: {exShow.Message}")
                End Try
            End Sub

            If Application.Current?.Dispatcher IsNot Nothing Then
                If Application.Current.Dispatcher.CheckAccess() Then
                    showAction()
                Else
                    Application.Current.Dispatcher.Invoke(showAction)
                End If
            Else
                showAction()
            End If
        Catch ex As Exception
            AppLogger.LogApp($"[ACCOUNT_LOAD_ERROR] Failed to show corruption warning dialog: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Recursively deletes a profile directory strictly off the UI thread using progressive backoff retries
    ''' to wait for WebView2/Chromium or antivirus file locks to be released.
    ''' </summary>
    Public Shared Function DeleteDirectoryWithRetryAsync(dirPath As String, Optional maxAttempts As Integer = 5) As Task(Of Boolean)
        Return ProfileCleanupPolicy.DeleteDirectoryWithRetryAsync(dirPath, maxAttempts:=maxAttempts)
    End Function

    ''' <summary>
    ''' Inspects the filesystem for an anonymous orphan WebView2 profile (WV2Profile_ created without an account ID).
    ''' If exactly one account exists and no target profile or snapshot exists for it, safely reassociates the orphan
    ''' as the legacy profile of that account. If a valid target profile or snapshot already exists, migration is
    ''' strictly aborted, preserving the valid active session completely untouched (TASK-0090).
    ''' </summary>
    Private Sub MigrateOrphanProfile()
        If AccountLoadSafetyPolicy.ShouldInhibitCleanup(_loadFailed) Then Return
        Try
            Dim sharedDir = AppAccounts.SharedDataDirectory
            Dim orphan = Path.Combine(sharedDir, "WV2Profile_")
            If Not Directory.Exists(orphan) Then Return

            ' An anonymous profile cannot be attributed safely among multiple accounts.
            If _accounts Is Nothing OrElse _accounts.Count <> 1 Then
                AppLogger.LogApp("[ORPHAN_PRESERVED] Multiple accounts or no accounts; manual attribution required.")
                Return
            End If

            Dim firstAccount = _accounts(0)
            If firstAccount Is Nothing OrElse String.IsNullOrWhiteSpace(firstAccount.Id) Then
                AppLogger.LogApp("[ORPHAN_PRESERVED] First account ID is missing or invalid.")
                Return
            End If

            Dim accountId = firstAccount.Id

            ' Check if target profile or any snapshot/backup already exists on disk (TASK-0090)
            If Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(sharedDir, accountId) Then
                AppLogger.LogApp($"[ORPHAN_PRESERVED] Valid existing profile or snapshot already exists for account '{accountId}'; orphan will never overwrite it.")
                Return
            End If

            Dim legacyTarget = Path.Combine(sharedDir, $"{ProfileIsolationPolicy.LegacyProfilePrefix}{accountId}")
            Directory.Move(orphan, legacyTarget)
            AppLogger.LogApp($"[ORPHAN_MIGRATED] Safely migrated orphan profile '{orphan}' to target '{legacyTarget}' for account '{accountId}'.")
        Catch ex As Exception
            AppLogger.LogApp($"[ORPHAN_MIGRATION_FAILED] {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Migra in modo non distruttivo e ripristina i profili (legacy o v1.3.5-beta)
    ''' nella struttura corretta dei profili nativi di WebView2 (data/webview/EBWebView/WV2Profile_{id}) (TODO #103).
    ''' </summary>
    Private Sub MigrateLegacyProfilesToNativeProfiles()
        If AccountLoadSafetyPolicy.ShouldInhibitCleanup(_loadFailed) Then Return
        Try
            Dim sharedDir = AppAccounts.SharedDataDirectory
            If Not Directory.Exists(sharedDir) Then Return

            Dim ebWebViewDir = Path.Combine(sharedDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
            If Not Directory.Exists(ebWebViewDir) Then
                Directory.CreateDirectory(ebWebViewDir)
            End If

            ' 1. Sincronizza o ripristina la chiave master os_crypt.encrypted_key in EBWebView\Local State
            MigrateOrRestoreLocalStateEncryptionKey(sharedDir, ebWebViewDir)

            ' 2. Per ogni account registrato, assicurati che la cartella nativa WV2Profile_ abbia tutti i dati
            For Each acc In _accounts
                Dim targetProfileDir = ProfileIsolationPolicy.GetNativeProfileDirectory(sharedDir, acc.Id)
                If String.IsNullOrEmpty(targetProfileDir) Then Continue For

                ' Cerca tutte le possibili sorgenti contenenti dati di sessione (in ordine di priorità)
                Dim candidateSources As New List(Of String)

                ' A) Sorgente da v1.3.5-beta: EBWebView\Account_{id} o EBWebView\{ProfileName}
                Dim betaDir1 = Path.Combine(ebWebViewDir, acc.ProfileName)
                If Directory.Exists(betaDir1) AndAlso Not String.Equals(betaDir1, targetProfileDir, StringComparison.OrdinalIgnoreCase) Then
                    candidateSources.Add(betaDir1)
                End If
                Dim betaDir2 = Path.Combine(ebWebViewDir, "Account_" & acc.Id)
                If Directory.Exists(betaDir2) AndAlso Not String.Equals(betaDir2, targetProfileDir, StringComparison.OrdinalIgnoreCase) Then
                    candidateSources.Add(betaDir2)
                End If

                ' B) Sorgente legacy pura: data/webview/WV2Profile_{id}
                Dim legacyDir = Path.Combine(sharedDir, $"{ProfileIsolationPolicy.LegacyProfilePrefix}{acc.Id}")
                If Directory.Exists(legacyDir) Then candidateSources.Add(legacyDir)

                ' C) Sorgente legacy rinominata: data/webview/WV2Profile_{id}.migrated
                Dim migratedDir = legacyDir & ".migrated"
                If Directory.Exists(migratedDir) Then candidateSources.Add(migratedDir)

                ' D) Sorgente legacy backup: data/webview/WV2Profile_{id}.previous o _Snapshot
                Dim prevDir = legacyDir & ".previous"
                If Directory.Exists(prevDir) Then candidateSources.Add(prevDir)
                Dim snapDir = legacyDir & "_Snapshot"
                If Directory.Exists(snapDir) Then candidateSources.Add(snapDir)

                ' Se targetProfileDir non esiste, crealo
                If Not Directory.Exists(targetProfileDir) Then
                    Directory.CreateDirectory(targetProfileDir)
                End If

                ' Controlla se targetProfileDir ha già dati reali validi (es. IndexedDB consistente)
                Dim targetHasRealData = HasSubstantialProfileData(targetProfileDir)

                For Each srcCandidate In candidateSources
                    Dim dataDir = ResolveDataDirectoryInsideSource(srcCandidate)
                    If String.IsNullOrEmpty(dataDir) OrElse Not Directory.Exists(dataDir) Then Continue For
                    If Not HasSubstantialProfileData(dataDir) Then Continue For

                    If Not targetHasRealData Then
                        AppLogger.LogApp($"[PROFILE_MIGRATING] Migrazione dati profilo da '{dataDir}' a '{targetProfileDir}' per account {acc.Id} ({acc.Name})")
                        CopyDirectoryRecursively(dataDir, targetProfileDir)
                        targetHasRealData = True
                        AppLogger.LogApp($"[PROFILE_MIGRATED] Dati ripristinati con successo in '{targetProfileDir}' per account {acc.Id}")
                    End If

                    ' Clean up obsolete beta directory EBWebView\Account_{id} off the UI thread.
                    If srcCandidate.StartsWith(ebWebViewDir, StringComparison.OrdinalIgnoreCase) AndAlso
                       Not String.Equals(srcCandidate, targetProfileDir, StringComparison.OrdinalIgnoreCase) Then
                        Dim obsoleteBetaDir = srcCandidate
                        Dim ignoreBetaDirCleanup = Task.Run(Async Function()
                            If Await DeleteDirectoryWithRetryAsync(obsoleteBetaDir, maxAttempts:=5).ConfigureAwait(False) Then
                                AppLogger.LogApp($"[CLEANUP_BETA_DIR] Removed obsolete directory: {obsoleteBetaDir}")
                            End If
                        End Function)
                    End If
                Next

                ' Se la directory legacy esiste ancora e targetProfileDir ha dati validi, rinominala in .migrated
                If Directory.Exists(legacyDir) AndAlso targetHasRealData Then
                    Dim backupDir = legacyDir & ".migrated"
                    If Not Directory.Exists(backupDir) Then
                        Try
                            Directory.Move(legacyDir, backupDir)
                        Catch
                        End Try
                    End If
                End If
            Next

            ' 3. Pulizia automatica delle copie di migrazione legacy (.migrated, .previous, _Snapshot, .bak)
            ' una volta verificato che i dati di sessione nativi sono presenti e consistenti (TODO #103)
            CleanupObsoleteMigrationBackups(sharedDir, ebWebViewDir)
        Catch ex As Exception
            AppLogger.LogApp($"[PROFILE_MIGRATION_FATAL] Errore generale MigrateLegacyProfilesToNativeProfiles: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' Safely removes legacy backup and migration copies (.migrated, .previous, _Snapshot, .bak)
    ''' from historical profiles in data/webview/ strictly off the UI thread once the native profile
    ''' in EBWebView/ is verified to contain valid session data.
    ''' </summary>
    Private Sub CleanupObsoleteMigrationBackups(sharedDir As String, ebWebViewDir As String)
        Try
            If Not Directory.Exists(sharedDir) OrElse Not Directory.Exists(ebWebViewDir) Then Return

            Dim pathsToPurge As New List(Of String)()
            For Each acc In _accounts
                If ProfileIsolationPolicy.CanSafelyPurgeMigrationBackups(sharedDir, acc.Id) Then
                    Dim obsoleteCandidates = ProfileIsolationPolicy.GetObsoleteMigrationBackupDirectories(sharedDir, acc.Id)
                    For Each obs In obsoleteCandidates
                        If Directory.Exists(obs) Then
                            pathsToPurge.Add(obs)
                        End If
                    Next
                End If
            Next

            If pathsToPurge.Count > 0 Then
                Dim ignoreMigrationCleanup = Task.Run(Async Function()
                    For Each obs In pathsToPurge
                        Try
                            If Await DeleteDirectoryWithRetryAsync(obs, maxAttempts:=5).ConfigureAwait(False) Then
                                AppLogger.LogApp($"[CLEANUP_MIGRATION] Removed obsolete backup/migration directory: {obs}")
                            Else
                                AppLogger.LogApp($"[CLEANUP_MIGRATION_WARN] Failed to remove '{obs}' after retries.")
                            End If
                        Catch exObs As Exception
                            AppLogger.LogApp($"[CLEANUP_MIGRATION_WARN] Unable to remove '{obs}': {exObs.Message}")
                        End Try
                    Next
                End Function)
            End If
        Catch ex As Exception
            AppLogger.LogApp($"[CLEANUP_MIGRATION_ERROR] {ex.Message}")
        End Try
    End Sub

    Private Shared Sub MigrateOrRestoreLocalStateEncryptionKey(sharedDir As String, ebWebViewDir As String)
        Try
            Dim targetLocalState = Path.Combine(ebWebViewDir, "Local State")
            Dim legacyKey As String = Nothing

            ' Cerca la chiave DPAPI nei profili legacy
            If Directory.Exists(sharedDir) Then
                For Each dirPath In Directory.GetDirectories(sharedDir)
                    Dim dName = Path.GetFileName(dirPath)
                    If dName.StartsWith(ProfileIsolationPolicy.LegacyProfilePrefix, StringComparison.OrdinalIgnoreCase) Then
                        Dim candPath = Path.Combine(dirPath, ProfileIsolationPolicy.SharedEbWebViewFolder, "Local State")
                        If File.Exists(candPath) Then
                            legacyKey = ExtractOsCryptEncryptedKey(candPath)
                            If Not String.IsNullOrEmpty(legacyKey) Then Exit For
                        End If
                    End If
                Next
            End If

            If String.IsNullOrEmpty(legacyKey) Then Return

            If Not File.Exists(targetLocalState) Then
                ' Copia un file Local State legacy di riferimento come base iniziale
                For Each dirPath In Directory.GetDirectories(sharedDir)
                    Dim candPath = Path.Combine(dirPath, ProfileIsolationPolicy.SharedEbWebViewFolder, "Local State")
                    If File.Exists(candPath) Then
                        File.Copy(candPath, targetLocalState, True)
                        AppLogger.LogApp($"[LOCAL_STATE_SEEDED] Inizializzato Local State condiviso da '{candPath}'")
                        Return
                    End If
                Next
            Else
                ' Se esiste già, verifica se la chiave corrisponde
                Dim currentKey = ExtractOsCryptEncryptedKey(targetLocalState)
                If Not String.IsNullOrEmpty(currentKey) AndAlso Not String.Equals(currentKey, legacyKey, StringComparison.Ordinal) Then
                    Dim content = File.ReadAllText(targetLocalState, System.Text.Encoding.UTF8)
                    Dim updatedContent = content.Replace($"""encrypted_key"":""{currentKey}""", $"""encrypted_key"":""{legacyKey}""")
                    If Not String.Equals(content, updatedContent, StringComparison.Ordinal) Then
                        File.WriteAllText(targetLocalState, updatedContent, System.Text.Encoding.UTF8)
                        AppLogger.LogApp("[LOCAL_STATE_KEY_RESTORED] Chiave master os_crypt.encrypted_key sincronizzata con i profili legacy per preservare i cookie.")
                    End If
                End If
            End If
        Catch ex As Exception
            AppLogger.LogApp($"[LOCAL_STATE_SYNC_ERROR] {ex.Message}")
        End Try
    End Sub

    Private Shared Function ExtractOsCryptEncryptedKey(localStatePath As String) As String
        Try
            If Not File.Exists(localStatePath) Then Return Nothing
            Dim text = File.ReadAllText(localStatePath, System.Text.Encoding.UTF8)
            Dim m = System.Text.RegularExpressions.Regex.Match(text, """encrypted_key""\s*:\s*""([^""]+)""")
            If m.Success Then Return m.Groups(1).Value
        Catch
        End Try
        Return Nothing
    End Function

    Private Shared Function HasSubstantialProfileData(dirPath As String) As Boolean
        Return ProfileIsolationPolicy.HasSubstantialProfileData(dirPath)
    End Function

    Private Shared Function ResolveDataDirectoryInsideSource(sourceDir As String) As String
        If String.IsNullOrWhiteSpace(sourceDir) OrElse Not Directory.Exists(sourceDir) Then Return Nothing
        Dim ebDefault = Path.Combine(sourceDir, ProfileIsolationPolicy.SharedEbWebViewFolder, "Default")
        If Directory.Exists(ebDefault) Then Return ebDefault
        Dim def = Path.Combine(sourceDir, "Default")
        If Directory.Exists(def) Then Return def
        If Directory.Exists(Path.Combine(sourceDir, "IndexedDB")) Then Return sourceDir
        Return sourceDir
    End Function

    Private Shared Sub CopyDirectoryRecursively(sourceDir As String, targetDir As String)
        Directory.CreateDirectory(targetDir)
        For Each file In Directory.EnumerateFiles(sourceDir)
            Dim destFile = Path.Combine(targetDir, Path.GetFileName(file))
            Try
                System.IO.File.Copy(file, destFile, overwrite:=True)
            Catch
            End Try
        Next
        For Each subDir In Directory.EnumerateDirectories(sourceDir)
            Dim destSubDir = Path.Combine(targetDir, Path.GetFileName(subDir))
            CopyDirectoryRecursively(subDir, destSubDir)
        Next
    End Sub

    ''' <summary>
    ''' Non-destructively moves unreferenced WebView2 profile folders to data/webview/_trash/
    ''' and performs deferred progressive-backoff deletion of expired trash entries and unreferenced
    ''' local staging directories strictly inside Task.Run off the UI thread (TASK-0096).
    ''' </summary>
    Public Function CleanupUnusedProfilesAsync(activeIds As List(Of String)) As Task
        If AccountLoadSafetyPolicy.ShouldInhibitCleanup(_loadFailed) Then
            AppLogger.LogApp("[CLEANUP_INHIBITED] Profile cleanup inhibited because load failed (_loadFailed=True).")
            Return Task.CompletedTask
        End If

        ' Snapshot _accounts on the caller thread before Task.Run so UI mutations cannot race background enumeration.
        Dim accountSnapshot = If(_accounts IsNot Nothing, _accounts.ToList(), New List(Of AppAccounts)())
        Dim idSnapshot As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        If activeIds IsNot Nothing Then
            For Each id In activeIds
                If Not String.IsNullOrWhiteSpace(id) Then idSnapshot.Add(id)
            Next
        End If
        Dim profileNamesSnapshot As New List(Of String)()
        Dim nativeFoldersSnapshot As New List(Of String)()
        For Each acc In accountSnapshot
            If acc Is Nothing Then Continue For
            If Not String.IsNullOrWhiteSpace(acc.Id) Then
                idSnapshot.Add(acc.Id)
                nativeFoldersSnapshot.Add(ProfileIsolationPolicy.GetNativeProfileFolderName(acc.Id))
            End If
            If Not String.IsNullOrWhiteSpace(acc.ProfileName) Then
                profileNamesSnapshot.Add(acc.ProfileName)
            End If
        Next

        Dim sharedDir = AppAccounts.SharedDataDirectory
        Dim isNetwork = NetworkProfileSync.IsRunningOnNetwork
        Dim stagingBase = If(isNetwork, NetworkProfileSync.LocalStagingBaseDirectory, Nothing)

        Return ProfileCleanupPolicy.CleanupUnusedProfilesAsync(
            sharedDir:=sharedDir,
            activeIds:=idSnapshot.ToList(),
            activeProfileNames:=profileNamesSnapshot,
            activeNativeFolderNames:=nativeFoldersSnapshot,
            loadFailed:=_loadFailed,
            isRunningOnNetwork:=isNetwork,
            localStagingBaseDir:=stagingBase)
    End Function

    ''' <summary>
    ''' Esegue una pulizia preventiva delle cartelle di cache volatile e diagnostica (ShaderCache, GPUCache, Crashpad)
    ''' su tutti i profili presenti su disco prima dell'inizializzazione dei processi WebView2 o alla chiusura.
    ''' </summary>
    Public Async Function CleanupTransientCachesAsync(Optional purgeDiskAndCodeCache As Boolean = False) As Task
        Await Task.Run(Sub()
            Try
                Dim sharedDir = AppAccounts.SharedDataDirectory
                If Directory.Exists(sharedDir) Then
                    ' Bonifica automatica delle cartelle e file spazzatura orfani (TODO #105)
                    CleanWebViewJunkFolders(sharedDir)

                    ' Pulizia cache nei profili nativi sotto EBWebView (TODO #103)
                    Dim ebWebViewDir = Path.Combine(sharedDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
                    If Directory.Exists(ebWebViewDir) Then
                        AppAccounts.CleanTransientCacheFolders(ebWebViewDir, purgeDiskAndCodeCache:=purgeDiskAndCodeCache)
                    End If

                    For Each profileDir In Directory.EnumerateDirectories(sharedDir, "WV2Profile_*")
                        Dim dirName = Path.GetFileName(profileDir)
                        If dirName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) OrElse dirName.Contains(".bak_") Then
                            Continue For
                        End If
                        AppAccounts.CleanTransientCacheFolders(profileDir, purgeDiskAndCodeCache:=purgeDiskAndCodeCache)
                    Next
                End If

                ' Pulizia cache anche nello staging locale se attivo
                If NetworkProfileSync.IsRunningOnNetwork Then
                    Dim stagingBase = NetworkProfileSync.LocalStagingBaseDirectory
                    If Directory.Exists(stagingBase) Then
                        For Each localProfileDir In Directory.EnumerateDirectories(stagingBase, "WV2Profile_*")
                            AppAccounts.CleanTransientCacheFolders(localProfileDir, purgeDiskAndCodeCache:=purgeDiskAndCodeCache)
                        Next
                    End If
                End If
            Catch ex As Exception
                Debug.WriteLine($"CleanupTransientCachesAsync error: {ex.Message}")
            End Try
        End Sub)
    End Function

    ''' <summary>
    ''' Routine di rimozione sicura delle cartelle e dei file spazzatura all'avvio dell'applicazione (TODO #105).
    ''' </summary>
    Public Sub CleanWebViewJunkFolders(baseDataPath As String)
        StartupJunkCleanupPolicy.CleanWebViewJunkFolders(baseDataPath)
    End Sub

    ''' <summary>
    ''' Esegue la compattazione chirurgica a caldo della cache WebView2 per il controllo specificato (TODO #104).
    ''' </summary>
    Public Async Function CompactWebViewProfileAsync(webView As Microsoft.Web.WebView2.Wpf.WebView2) As Task(Of Boolean)
        Return Await CacheCompactionPolicy.CompactWebViewProfileAsync(webView)
    End Function

    ''' <summary>
    ''' Esegue la compattazione a caldo della cache su tutti gli account con WebView2 attiva (TODO #104).
    ''' </summary>
    ''' <returns>Numero di profili attivi compattati con successo.</returns>
    Public Async Function CompactAllWebViewsProfileAsync() As Task(Of Integer)
        Dim count As Integer = 0
        For Each acc In _accounts
            Try
                If acc.WebView?.CoreWebView2?.Profile IsNot Nothing Then
                    Dim ok = Await acc.CompactWebViewProfileAsync()
                    If ok Then count += 1
                End If
            Catch ex As Exception
                Debug.WriteLine($"CompactAllWebViewsProfileAsync account {acc.Id} error: {ex.Message}")
            End Try
        Next
        AppLogger.LogApp($"[HOT_COMPACTION] Compacted {count} active profile(s)")
        Return count
    End Function

    ''' <summary>
    ''' Esegue la pulizia selettiva e profonda della cache su tutti gli account preservando login, sessioni e cookie (TODO #72).
    ''' </summary>
    Public Async Function SmartCleanCachePreservingLoginAsync() As Task
        ' 1. Esegue la pulizia a runtime per tutti gli account con WebView2 aperta
        For Each acc In _accounts
            Try
                Await acc.SmartCleanCachePreservingLoginAsync()
            Catch ex As Exception
                Debug.WriteLine($"SmartCleanCache account {acc.Id} error: {ex.Message}")
            End Try
        Next

        ' 2. Esegue la bonifica completa su disco eliminando le cartelle di cache e shader volatili su tutti i profili
        Await CleanupTransientCachesAsync(purgeDiskAndCodeCache:=True)
    End Function

    ''' <summary>
    ''' Pre-synchronizes all account profiles from the network master into local staging
    ''' BEFORE the shared CoreWebView2Environment is created and msedgewebview2.exe locks profile folders (TASK-0140).
    ''' </summary>
    Public Async Function PreSyncAllNetworkProfilesBeforeBrowserStartAsync(settings As SettingsController) As Task
        Dim enableStaging = (settings Is Nothing OrElse settings.EnableNetworkProfileStaging)
        If Not SessionRecoveryPolicy.ShouldPreSyncBeforeSharedEnvironment(
            NetworkProfileSync.IsRunningOnNetwork,
            enableStaging,
            AppAccounts.SharedEnvironment IsNot Nothing) Then
            Return
        End If

        Dim snapshot = _accounts.ToList()
        If snapshot.Count = 0 Then Return

        AppLogger.LogSync($"[PRE_SYNC_BATCH_START] Pre-syncing {snapshot.Count} account(s) before shared WebView2 environment creation.")
        For Each acc In snapshot
            If acc Is Nothing Then Continue For
            Try
                Await acc.PrepareNetworkStagingBeforeBrowserStartAsync(settings)
            Catch ex As Exception
                AppLogger.LogSync($"[PRE_SYNC_ACCOUNT_ERROR] account={acc.Id}: {ex.Message}")
            End Try
        Next
        AppLogger.LogSync("[PRE_SYNC_BATCH_COMPLETE] All eligible profiles processed before WebView2 start.")
    End Function

    ''' <summary>
    ''' Closes all WebView2 controls and waits for the shared browser process group to exit (TODO #73, TASK-0140).
    ''' </summary>
    Public Async Function CloseAllWebViewsAsync(Optional browserExitTimeoutMs As Integer = 10000) As Task(Of Boolean)
        Dim activeLifetime = _accounts.Select(Function(a) a.BrowserLifetime).FirstOrDefault(Function(l) l IsNot Nothing)
        Dim results = Await Task.WhenAll(_accounts.Select(Function(acc) acc.CloseWebViewAsync(browserExitTimeoutMs)).ToArray())
        Dim browserExited As Boolean = True
        If activeLifetime IsNot Nothing Then
            browserExited = Await activeLifetime.WaitForExitAsync(browserExitTimeoutMs)
        End If
        Return results.All(Function(closed) closed) AndAlso browserExited
    End Function

    ''' <summary>
    ''' Exports all local staging profiles to the network master using WhatsApp-First priority ordering
    ''' and 1-second network-interruption retries while keeping data cached locally (TODO #73, TASK-0141, TASK-0142).
    ''' </summary>
    Public Async Function SyncAllProfilesToNetworkAsync(Optional isPeriodic As Boolean = False,
                                                        Optional onStatusUpdate As Action(Of String) = Nothing,
                                                        Optional onNetworkRetry As Action(Of String, Integer) = Nothing,
                                                        Optional cancellationToken As Threading.CancellationToken = Nothing) As Task
        If isPeriodic Then Return
        Dim activeNetworkAccounts = _accounts.ToList().Where(Function(a) a.UsesNetworkStaging).ToList()
        If activeNetworkAccounts.Count = 0 Then Return

        Dim shareWaAcrossPcs = If(_settingsController IsNot Nothing, _settingsController.ShareWhatsAppSessionAcrossPcs, True)

        ' Partition accounts by export priority: WhatsApp (priority 0) ALWAYS exports first with 100% SMB bandwidth (TASK-0142).
        Dim orderedAccounts = activeNetworkAccounts.OrderBy(Function(a) SessionRecoveryPolicy.GetExportPriority(a.PlatformType)).ToList()
        Dim priorityAccounts = orderedAccounts.Where(Function(a) SessionRecoveryPolicy.GetExportPriority(a.PlatformType) = 0).ToList()
        Dim secondaryAccounts = orderedAccounts.Where(Function(a) SessionRecoveryPolicy.GetExportPriority(a.PlatformType) > 0).ToList()

        Dim exportOneAsync As Func(Of AppAccounts, Task) = Async Function(acc As AppAccounts)
            Try
                If acc.BrowserProfileReleased Then
                    If Not SessionRecoveryPolicy.ShouldExportProfileToMaster(acc.PlatformType, acc.LastKnownSessionUiState) Then
                        AppLogger.LogSync($"[EXPORT_REFUSED_LOGGED_OUT] account={acc.Id}, platform={acc.Platform}, uiState={acc.LastKnownSessionUiState}; skipping master export to prevent overwriting a healthy session.")
                    Else
                        Dim machineScoped = Not SessionRecoveryPolicy.AllowsCrossMachineProfileSync(acc.PlatformType, shareWaAcrossPcs)
                        Dim saved = Await NetworkProfileSync.SyncLocalStagingToMasterWithRetryAsync(
                            acc.Id,
                            acc.Platform,
                            browserExited:=True,
                            machineScoped:=machineScoped,
                            retryIntervalMs:=SessionRecoveryPolicy.NetworkExportRetryIntervalMs,
                            onRetryStatus:=Sub(attempt, reason)
                                onNetworkRetry?.Invoke(acc.Name, attempt)
                            End Sub,
                            cancellationToken:=cancellationToken)
                        If Not saved Then AppLogger.LogSync($"[EXPORT_NOT_SAVED] account={acc.Id}; local profile retained in cache.")
                    End If
                Else
                    AppLogger.LogSync($"[EXPORT_SKIPPED] account={acc.Id}; no confirmed browser exit.")
                End If
            Finally
                ' All views were closed before this method is called. On a timeout or cancellation no
                ' partial copy is published; the OS releases any remaining lease on process exit.
                If acc.CanReleaseNetworkLease Then NetworkProfileSync.ReleaseSessionLock(acc.Id)
            End Try
        End Function

        ' Phase 1: WhatsApp accounts exported first, sequentially, with dedicated SMB bandwidth.
        For Each waAcc In priorityAccounts
            If cancellationToken.IsCancellationRequested Then Exit For
            onStatusUpdate?.Invoke(waAcc.Name)
            Await exportOneAsync(waAcc)
        Next

        ' Phase 2: All remaining accounts exported after WhatsApp is safely persisted on the network share.
        If secondaryAccounts.Count > 0 AndAlso Not cancellationToken.IsCancellationRequested Then
            Dim secondaryTasks = secondaryAccounts.Select(Function(acc) exportOneAsync(acc)).ToArray()
            Await Task.WhenAll(secondaryTasks)
        End If
    End Function

    ''' <summary>
    ''' Crea l'account predefinito o ricostruisce gli account da eventuali cartelle di profilo esistenti su disco
    ''' quando non è presente alcuna configurazione precedente, prevenendo la perdita di profili preesistenti.
    ''' </summary>
    Private Async Function CreateDefaultAccountAsync() As Task
        Debug.WriteLine("CreateDefaultAccount: nessun account caricato, inizio fallback non distruttivo")
        Dim restoredAccounts As New List(Of AppAccounts)()

        Try
            Dim sharedDir = AppAccounts.SharedDataDirectory
            Debug.WriteLine($"CreateDefaultAccount: sharedDir={sharedDir}, exists={Directory.Exists(sharedDir)}")
            If Directory.Exists(sharedDir) Then
                ' 1. If an anonymous orphan profile (WV2Profile_) is present, assign it to a new unique ID without overwriting
                If Not AccountLoadSafetyPolicy.ShouldInhibitCleanup(_loadFailed) Then
                    Dim orphanProfile = Path.Combine(sharedDir, "WV2Profile_")
                    If Directory.Exists(orphanProfile) Then
                        Dim newOrphanId = AppAccounts.GenerateId()
                        Dim targetDir = Path.Combine(sharedDir, $"WV2Profile_{newOrphanId}")
                        If Not Directory.Exists(targetDir) Then
                            Try
                                Directory.Move(orphanProfile, targetDir)
                                Debug.WriteLine($"CreateDefaultAccount: moved anonymous orphan {orphanProfile} -> {targetDir}")
                            Catch ex As Exception
                                Debug.WriteLine($"CreateDefaultAccount: error moving orphan: {ex.Message}")
                            End Try
                        End If
                    End If
                End If

                ' 2. Scansione non ricorsiva delle cartelle di profilo valide esistenti a livello principale (escludendo cestino e backup)
                Dim existingDirs = Directory.EnumerateDirectories(sharedDir, "WV2Profile_*", SearchOption.TopDirectoryOnly)
                Dim index = 1
                For Each pDir In existingDirs
                    Dim dirName = Path.GetFileName(pDir)
                    If dirName.Equals("WV2Profile_", StringComparison.OrdinalIgnoreCase) OrElse
                       dirName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) OrElse
                       dirName.Contains(".bak_") OrElse
                       dirName.EndsWith("_Snapshot", StringComparison.OrdinalIgnoreCase) OrElse
                       dirName.EndsWith(".previous", StringComparison.OrdinalIgnoreCase) OrElse
                       dirName.Contains(".incoming-") Then
                        Continue For
                    End If

                    Dim pId = dirName.Substring("WV2Profile_".Length)
                    If Not String.IsNullOrEmpty(pId) Then
                        Dim accName = $"Account {index}"
                        Dim isFirst = (index = 1)
                        restoredAccounts.Add(New AppAccounts(pId, accName, isFirst))
                        index += 1
                        If index > MaxAccounts Then Exit For
                    End If
                Next

                ' 2b. Scansione non ricorsiva dei profili nativi esistenti in EBWebView/WV2Profile_* o EBWebView/Account_*
                Dim ebDir = Path.Combine(sharedDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
                If Directory.Exists(ebDir) Then
                    For Each pDir In Directory.EnumerateDirectories(ebDir)
                        Dim dName = Path.GetFileName(pDir)
                        If ProfileIsolationPolicy.IsNativeAccountProfileDirectory(dName) Then
                            Dim pId = ProfileIsolationPolicy.ExtractAccountIdFromProfileDirectory(dName)
                            If Not String.IsNullOrEmpty(pId) AndAlso Not restoredAccounts.Any(Function(a) a.Id.Equals(pId, StringComparison.OrdinalIgnoreCase)) Then
                                Dim accName = $"Account {index}"
                                Dim isFirst = (index = 1)
                                restoredAccounts.Add(New AppAccounts(pId, accName, isFirst))
                                index += 1
                                If index > MaxAccounts Then Exit For
                            End If
                        End If
                    Next
                End If
            End If
        Catch ex As Exception
            Debug.WriteLine($"Error searching existing profile dirs: {ex.Message}")
        End Try

        ' Se non è stato possibile recuperare alcun profilo esistente su disco, crea un account predefinito ex-novo
        If restoredAccounts.Count = 0 Then
            Dim accountId = AppAccounts.GenerateId()
            Dim defaultAccount As New AppAccounts(accountId, "Account 1", True)
            restoredAccounts.Add(defaultAccount)
        End If

        _accounts = New ObservableCollection(Of AppAccounts)(restoredAccounts)
        _currentAccount = _accounts.FirstOrDefault(Function(a) a.IsActive)
        If _currentAccount Is Nothing AndAlso _accounts.Count > 0 Then
            _currentAccount = _accounts.First()
            _currentAccount.IsActive = True
        End If
        _isDirty = True
        
        Await SaveAccountsAsync(force:=True)
        ' No automatic profile/cache cleanup during account discovery.
        
        NotifyPropertyChanged(NameOf(Accounts))
        NotifyPropertyChanged(NameOf(CurrentAccount))
        NotifyPropertyChanged(NameOf(CanAddAccount))
        NotifyPropertyChanged(NameOf(HasExcessAccounts))
        NotifyPropertyChanged(NameOf(ExcessAccountsCount))
    End Function

    ''' <summary>
    ''' Salva l'elenco corrente degli account nel file di configurazione tramite SettingsController.
    ''' </summary>
    ''' <param name="force">Se true, forzatura del salvataggio anche se non ci sono modifiche rilevate.</param>
    Public Async Function SaveAccountsAsync(Optional force As Boolean = False) As Task
        If AccountLoadSafetyPolicy.ShouldInhibitSave(_loadFailed) Then
            AppLogger.LogApp("[SAVE_INHIBITED] Saving accounts inhibited because load failed (_loadFailed=True).")
            Debug.WriteLine("SaveAccountsAsync: Inibito a causa di errore di caricamento/deserializzazione precedente (_loadFailed = True)")
            Return
        End If

        If Not _isDirty AndAlso Not force Then Return
        If _settingsController Is Nothing Then Return

        Dim settings = Await _settingsController.ReadSettingsAsync()
        
        settings("accounts") = _accounts
        
        Await _settingsController.WriteSettingsAsync(settings)
        _isDirty = False
    End Function

    ''' <summary>
    ''' Aggiunge un nuovo account specificando facoltativamente il nome e la piattaforma (WhatsApp, Telegram, OpenClaw o Hermes).
    ''' </summary>
    Public Async Function AddAccountAsync(Optional name As String = Nothing, Optional platform As String = "WhatsApp") As Task(Of Boolean)
        If Not CanAddAccount Then
            Debug.WriteLine($"AddAccountAsync: impossibile aggiungere l'account, limite massimo ({MaxAccounts}) raggiunto o superato ({_accounts.Count}).")
            Return False
        End If

        Dim accountId = AppAccounts.GenerateId()
        Dim def = PlatformRegistry.Get(platform)
        Dim cleanPlatform = def.Id
        Dim platformLabel = def.DisplayName
        
        Dim accountName = name
        If String.IsNullOrWhiteSpace(accountName) Then
            Dim existingNames = _accounts.Select(Function(a) a.Name).ToHashSet()
            For i As Integer = 1 To MaxAccounts + 1
                Dim candidate = $"{platformLabel} {i}"
                If Not existingNames.Contains(candidate) Then
                    accountName = candidate
                    Exit For
                End If
            Next
            If String.IsNullOrWhiteSpace(accountName) Then
                accountName = $"{platformLabel} {_accounts.Count + 1}"
            End If
        End If
        
        Dim newAccount As New AppAccounts(accountId, accountName, False, cleanPlatform)
        If def.RequiresLocalProxy Then
            newAccount.ServerUrl = def.DefaultUrl
            Dim usedPorts = _accounts.Where(Function(a) a.LocalProxyPort > 0).Select(Function(a) a.LocalProxyPort).ToHashSet()
            Dim portCandidate = def.DefaultPort
            While usedPorts.Contains(portCandidate)
                portCandidate += 1
            End While
            newAccount.LocalProxyPort = portCandidate
        End If

        _accounts.Add(newAccount)
        _isDirty = True
        Await SaveAccountsAsync()
        
        NotifyPropertyChanged(NameOf(Accounts))
        NotifyPropertyChanged(NameOf(CanAddAccount))
        NotifyPropertyChanged(NameOf(HasExcessAccounts))
        NotifyPropertyChanged(NameOf(ExcessAccountsCount))
        Return True
    End Function

    ''' <summary>
    ''' Aggiunge un nuovo account specificando la piattaforma tipizzata tramite enum ChatPlatform (TODO #68).
    ''' </summary>
    Public Async Function AddAccountAsync(platformType As ChatPlatform, Optional name As String = Nothing) As Task(Of Boolean)
        Return Await AddAccountAsync(name:=name, platform:=PlatformRegistry.Get(platformType).Id)
    End Function

    ''' <summary>
    ''' Removes the specified account, releases its WebView2 resources, and deletes its profile data from disk.
    ''' </summary>
    ''' <param name="accountId">Identifier of the account to remove.</param>
    Public Async Function RemoveAccountAsync(accountId As String) As Task
        If _accounts Is Nothing OrElse _accounts.Count <= 1 OrElse String.IsNullOrWhiteSpace(accountId) Then
            Debug.WriteLine("Cannot remove the last account or invalid accountId.")
            Return
        End If

        Dim accountToRemove = _accounts.FirstOrDefault(Function(a) a IsNot Nothing AndAlso String.Equals(a.Id, accountId, StringComparison.Ordinal))
        If accountToRemove Is Nothing Then Return
        If Not Await accountToRemove.CloseWebViewAsync() Then
            Throw New IOException("WebView2 has not released the account; profile removal cancelled.")
        End If

        _accounts.Remove(accountToRemove)
        _isDirty = True

        Dim currentAccountId = If(_currentAccount IsNot Nothing, _currentAccount.Id, Nothing)
        If AccountLoadSafetyPolicy.ShouldReassignCurrentAccountOnRemoval(currentAccountId, accountId) Then
            Dim fallbackId = AccountLoadSafetyPolicy.SelectFallbackActiveAccountId(
                _accounts.Select(Function(a) If(a IsNot Nothing, (a.Id, a.IsActive), (DirectCast(Nothing, String), False))))
            _currentAccount = If(fallbackId IsNot Nothing,
                _accounts.FirstOrDefault(Function(a) a IsNot Nothing AndAlso String.Equals(a.Id, fallbackId, StringComparison.Ordinal)),
                _accounts.FirstOrDefault(Function(a) a IsNot Nothing))
            If _currentAccount IsNot Nothing Then
                _currentAccount.IsActive = True
            End If
        End If

        NotifyPropertyChanged(NameOf(Accounts))
        NotifyPropertyChanged(NameOf(CurrentAccount))
        NotifyPropertyChanged(NameOf(CanAddAccount))
        NotifyPropertyChanged(NameOf(HasExcessAccounts))
        NotifyPropertyChanged(NameOf(ExcessAccountsCount))

        Try
            ' If the WebView2 profile is still active, delete the native Chromium profile (TODO #103).
            If accountToRemove.WebView?.CoreWebView2?.Profile IsNot Nothing Then
                Try
                    accountToRemove.WebView.CoreWebView2.Profile.Delete()
                Catch exProfDel As Exception
                    Debug.WriteLine($"Profile.Delete warning: {exProfDel.Message}")
                End Try
            End If
            ' Explicitly dispose WebView and attached listeners.
            accountToRemove.Dispose()
        Catch ex As Exception
            Debug.WriteLine($"Error disposing accountToRemove: {ex.Message}")
        End Try

        Dim dirsToRemove As New List(Of String)()
        Dim nativeProfDir = ProfileIsolationPolicy.GetNativeProfileDirectory(AppAccounts.SharedDataDirectory, accountId)
        If Directory.Exists(nativeProfDir) Then dirsToRemove.Add(nativeProfDir)
        Dim legacyProfDir = ProfileIsolationPolicy.GetLegacyProfileDirectory(AppAccounts.SharedDataDirectory, accountId)
        If Directory.Exists(legacyProfDir) Then dirsToRemove.Add(legacyProfDir)

        If Not AccountLoadSafetyPolicy.ShouldInhibitCleanup(_loadFailed) Then
            For Each profileDir In dirsToRemove
                Dim dirName = Path.GetFileName(profileDir)
                Dim trashDir = Path.Combine(AppAccounts.SharedDataDirectory, "_trash")
                Try
                    If Not Directory.Exists(trashDir) Then Directory.CreateDirectory(trashDir)
                    Dim trashDest = Path.Combine(trashDir, $"{dirName}_{DateTime.UtcNow:yyyyMMdd_HHmmss}")
                    Directory.Move(profileDir, trashDest)
                    Debug.WriteLine($"RemoveAccountAsync: profilo spostato in cestino: {profileDir} -> {trashDest}")
                    Dim deleteBgTask = Task.Run(Async Function()
                        Await Task.Delay(2000).ConfigureAwait(False)
                        Await DeleteDirectoryWithRetryAsync(trashDest, maxAttempts:=10).ConfigureAwait(False)
                    End Function)
                Catch ex As Exception
                    Debug.WriteLine($"RemoveAccountAsync: fallback to direct deferred deletion: {ex.Message}")
                    Dim fallbackDeleteTask = Task.Run(Async Function()
                        Await DeleteDirectoryWithRetryAsync(profileDir, maxAttempts:=10).ConfigureAwait(False)
                    End Function)
                End Try
            Next
        End If

        If accountToRemove.UsesNetworkStaging Then
            NetworkProfileSync.CleanLocalStaging(accountId)
            NetworkProfileSync.ReleaseSessionLock(accountId)
        End If

        Await SaveAccountsAsync()

    End Function

    ''' <summary>
    ''' Cambia l'account attivo portando in primo piano l'account con l'ID fornito.
    ''' </summary>
    ''' <param name="accountId">Identificativo dell'account da attivare.</param>
    Public Async Function SwitchAccountAsync(accountId As String) As Task
        If _currentAccount IsNot Nothing AndAlso _currentAccount.Id = accountId Then Return

        Dim newAccount = _accounts.FirstOrDefault(Function(a) a.Id = accountId)
        If newAccount Is Nothing Then Return

        If _currentAccount IsNot Nothing Then
            _currentAccount.IsActive = False
        End If

        _currentAccount = newAccount
        _currentAccount.IsActive = True

        _isDirty = True
        Await SaveAccountsAsync()
        
        NotifyPropertyChanged(NameOf(Accounts))
        NotifyPropertyChanged(NameOf(CurrentAccount))
    End Function

    ''' <summary>
    ''' Updates the display name of the specified account after validating non-empty and unique constraints (TASK-0098).
    ''' Returns True if the account name is valid (updated or unchanged), False if rejected or account not found.
    ''' </summary>
    Public Async Function UpdateAccountNameAsync(accountId As String, newName As String) As Task(Of Boolean)
        If _accounts Is Nothing OrElse String.IsNullOrWhiteSpace(accountId) Then Return False

        Dim validation = AccountLoadSafetyPolicy.ValidateAccountNameChange(
            accountId,
            newName,
            _accounts.Where(Function(a) a IsNot Nothing).Select(Function(a) (a.Id, a.Name)))
        If Not validation.IsValid Then
            Debug.WriteLine($"UpdateAccountNameAsync: rejected rename for '{accountId}' ({validation.Status}).")
            Return False
        End If

        Dim account = _accounts.FirstOrDefault(Function(a) a IsNot Nothing AndAlso String.Equals(a.Id, accountId, StringComparison.Ordinal))
        If account Is Nothing Then Return False

        If String.Equals(account.Name, validation.NormalizedName, StringComparison.Ordinal) Then
            Return True
        End If

        account.Name = validation.NormalizedName
        _isDirty = True
        Await SaveAccountsAsync()
        NotifyPropertyChanged(NameOf(Accounts))
        Return True
    End Function

    ''' <summary>
    ''' Returns the 0-based index of the specified account ID in the ordered Accounts collection, or -1 if not found (TASK-0143).
    ''' </summary>
    Public Function GetAccountIndex(accountId As String) As Integer
        If _accounts Is Nothing OrElse String.IsNullOrWhiteSpace(accountId) Then Return -1
        For i As Integer = 0 To _accounts.Count - 1
            If _accounts(i) IsNot Nothing AndAlso String.Equals(_accounts(i).Id, accountId, StringComparison.Ordinal) Then
                Return i
            End If
        Next
        Return -1
    End Function

    ''' <summary>
    ''' Moves an account to a new 0-based index in the Accounts collection without disposing or reloading
    ''' active WebView2 instances, preserving the active account selection and persisting the order to settings.json (TASK-0143).
    ''' </summary>
    Public Async Function MoveAccountAsync(accountId As String, targetIndex As Integer) As Task(Of Boolean)
        If _accounts Is Nothing OrElse _accounts.Count < 2 OrElse String.IsNullOrWhiteSpace(accountId) Then
            Return False
        End If

        Dim ids = _accounts.Select(Function(a) If(a IsNot Nothing, a.Id, String.Empty)).ToList()
        Dim fromIndex As Integer = -1
        Dim toIndex As Integer = -1
        If Not AccountLoadSafetyPolicy.TryResolveAccountMove(ids, accountId, targetIndex, fromIndex, toIndex) Then
            Return False
        End If

        _accounts.Move(fromIndex, toIndex)
        _isDirty = True
        Await SaveAccountsAsync()
        NotifyPropertyChanged(NameOf(Accounts))
        Return True
    End Function

    ''' <summary>
    ''' Moves an account by a relative offset (e.g. -1 for left/up, +1 for right/down) without reloading WebView2 instances (TASK-0143).
    ''' </summary>
    Public Async Function MoveAccountByOffsetAsync(accountId As String, delta As Integer) As Task(Of Boolean)
        If _accounts Is Nothing OrElse _accounts.Count < 2 OrElse String.IsNullOrWhiteSpace(accountId) Then
            Return False
        End If

        Dim ids = _accounts.Select(Function(a) If(a IsNot Nothing, a.Id, String.Empty)).ToList()
        Dim fromIndex As Integer = -1
        Dim toIndex As Integer = -1
        If Not AccountLoadSafetyPolicy.TryResolveAccountMoveByOffset(ids, accountId, delta, fromIndex, toIndex) Then
            Return False
        End If

        Return Await MoveAccountAsync(accountId, toIndex)
    End Function

    ''' <summary>
    ''' Ricalcola lo stato globale delle notifiche quando cambia lo stato di un singolo account.
    ''' </summary>
    Public Sub HandleNotificationStateChanged(accountId As String, hasNotif As Boolean)
        Dim target = _accounts.FirstOrDefault(Function(a) a.Id = accountId)
        If target IsNot Nothing Then
            target.HasNotification = hasNotif
        End If

        If hasNotif Then
            HasAnyNotification = True
        Else
            HasAnyNotification = _accounts.Any(Function(a) a.HasNotification)
        End If
    End Sub

    Private _disposed As Boolean = False

    Public Sub Dispose() Implements IDisposable.Dispose
        Dispose(True)
        GC.SuppressFinalize(Me)
    End Sub

    Protected Overridable Sub Dispose(disposing As Boolean)
        If Not _disposed Then
            If disposing Then
                If _settingsController IsNot Nothing Then
                    RemoveHandler _settingsController.PropertyChanged, AddressOf OnSettingsPropertyChanged
                End If
            End If
            _disposed = True
        End If
    End Sub
    ''' <summary>
    ''' Abilita la compressione trasparente a livello di filesystem NTFS sulla cartella specificata (TODO #106).
    ''' </summary>
    Public Shared Sub EnableNtfsCompression(folderPath As String)
        NtfsCompressionPolicy.EnableNtfsCompression(folderPath)
    End Sub
End Class

''' <summary>
''' Modulo di estensione LINQ helper in stile VB.NET per facilitare il mapping delle collezioni.
''' </summary>
Module IEnumerableExtensions
    <Runtime.CompilerServices.Extension>
    Public Function Map(Of TSource, TResult)(source As IEnumerable(Of TSource), selector As Func(Of TSource, TResult)) As IEnumerable(Of TResult)
        Return source.Select(selector)
    End Function
End Module

