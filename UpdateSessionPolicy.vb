Option Explicit On
Option Strict On

Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Threading.Tasks

''' <summary>
''' Exclusive per-installation lock preventing concurrent updates of the same portable HidaChat installation
''' while allowing separate portable copies in different directories to update independently (TASK-0086).
''' Stores its lock file inside the installation's portable 'data/' folder.
''' </summary>
Public NotInheritable Class InstallationUpdateLock
    Implements IDisposable

    Private Shared ReadOnly _syncLock As New Object()
    Private Shared ReadOnly _activeInstalls As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

    Private ReadOnly _normalizedInstallDir As String
    Private ReadOnly _lockFilePath As String
    Private _stream As FileStream
    Private _disposed As Integer = 0

    Private Sub New(normalizedInstallDir As String, lockFilePath As String, stream As FileStream)
        _normalizedInstallDir = normalizedInstallDir
        _lockFilePath = lockFilePath
        _stream = stream
    End Sub

    Public ReadOnly Property InstallDirectory As String
        Get
            Return _normalizedInstallDir
        End Get
    End Property

    Public ReadOnly Property LockFilePath As String
        Get
            Return _lockFilePath
        End Get
    End Property

    ''' <summary>
    ''' Normalizes an installation directory path for consistent lock key comparison.
    ''' </summary>
    Public Shared Function NormalizeInstallDir(installDir As String) As String
        If String.IsNullOrWhiteSpace(installDir) Then Return String.Empty
        Try
            Return Path.GetFullPath(installDir.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Catch
            Return installDir.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        End Try
    End Function

    ''' <summary>
    ''' Attempts to acquire an exclusive update lock for the specified installation directory.
    ''' Returns False if another update for the same installation is already active (in-process or in another process).
    ''' </summary>
    Public Shared Function TryAcquire(installDir As String, ByRef lockHandle As InstallationUpdateLock) As Boolean
        lockHandle = Nothing
        Dim normDir = NormalizeInstallDir(installDir)
        If String.IsNullOrEmpty(normDir) Then Return False

        SyncLock _syncLock
            If _activeInstalls.Contains(normDir) Then
                Return False
            End If
            _activeInstalls.Add(normDir)
        End SyncLock

        Dim lockPath = Path.Combine(normDir, "data", ".update.lock")
        Dim fs As FileStream = Nothing
        Try
            Dim dataDir = Path.GetDirectoryName(lockPath)
            If Not String.IsNullOrEmpty(dataDir) AndAlso Not Directory.Exists(dataDir) Then
                Directory.CreateDirectory(dataDir)
            End If

            ' Exclusive write lock across processes (FileShare.Read permits diagnostic inspection).
            fs = New FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)

            Dim payload = JsonSerializer.Serialize(New Dictionary(Of String, Object) From {
                {"pid", Environment.ProcessId},
                {"machine", Environment.MachineName},
                {"installDir", normDir},
                {"startedUtc", DateTime.UtcNow.ToString("o")}
            })
            Dim bytes = Encoding.UTF8.GetBytes(payload)
            fs.SetLength(0)
            fs.Write(bytes, 0, bytes.Length)
            fs.Flush()

            lockHandle = New InstallationUpdateLock(normDir, lockPath, fs)
            Return True
        Catch ex As IOException
            If fs IsNot Nothing Then
                Try
                    fs.Dispose()
                Catch
                End Try
            End If
            SyncLock _syncLock
                _activeInstalls.Remove(normDir)
            End SyncLock
            Return False
        Catch ex As UnauthorizedAccessException
            If fs IsNot Nothing Then
                Try
                    fs.Dispose()
                Catch
                End Try
            End If
            ' Keep in-process guard active if directory is read-only; caller permission checks handle read-only folders.
            lockHandle = New InstallationUpdateLock(normDir, lockPath, Nothing)
            Return True
        Catch
            If fs IsNot Nothing Then
                Try
                    fs.Dispose()
                Catch
                End Try
            End If
            SyncLock _syncLock
                _activeInstalls.Remove(normDir)
            End SyncLock
            Return False
        End Try
    End Function

    ''' <summary>
    ''' Checks whether an installation directory currently has an active update lock.
    ''' </summary>
    Public Shared Function IsLocked(installDir As String) As Boolean
        Dim normDir = NormalizeInstallDir(installDir)
        If String.IsNullOrEmpty(normDir) Then Return False

        SyncLock _syncLock
            If _activeInstalls.Contains(normDir) Then Return True
        End SyncLock

        Dim lockPath = Path.Combine(normDir, "data", ".update.lock")
        If Not File.Exists(lockPath) Then Return False

        Try
            Using fs As New FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                Return False
            End Using
        Catch ex As IOException
            Return True
        Catch ex As UnauthorizedAccessException
            Return True
        Catch
            Return False
        End Try
    End Function

    ''' <summary>
    ''' Releases the installation update lock and cleans up the portable lock file when owned.
    ''' </summary>
    Public Sub Dispose() Implements IDisposable.Dispose
        If Interlocked.Exchange(_disposed, 1) <> 0 Then Return

        Dim hadStream = (_stream IsNot Nothing)
        If _stream IsNot Nothing Then
            Try
                _stream.Dispose()
            Catch
            End Try
            _stream = Nothing
        End If

        If hadStream Then
            Try
                If File.Exists(_lockFilePath) Then
                    File.Delete(_lockFilePath)
                End If
            Catch
            End Try
        End If

        SyncLock _syncLock
            _activeInstalls.Remove(_normalizedInstallDir)
        End SyncLock
    End Sub
End Class

''' <summary>
''' Exclusive per-session lock in the shared temporary directory protecting active update downloads
''' and extractions from being deleted by cleanup routines of other portable HidaChat copies (TASK-0086).
''' </summary>
Public NotInheritable Class UpdateSessionLock
    Implements IDisposable

    Private Shared ReadOnly _syncLock As New Object()
    Private Shared ReadOnly _activeSessionKeys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

    Private ReadOnly _sessionId As String
    Private ReadOnly _sessionKey As String
    Private ReadOnly _tempRoot As String
    Private ReadOnly _lockFilePath As String
    Private ReadOnly _tempDir As String
    Private ReadOnly _tempZipPath As String
    Private _stream As FileStream
    Private _disposed As Integer = 0

    ''' <summary>
    ''' When True, Dispose closes the stream and clears in-process tracking without deleting the lock file,
    ''' allowing the handed-off updater process to re-acquire the same session lock.
    ''' </summary>
    Public Property KeepLockFileOnDispose As Boolean = False

    Private Sub New(sessionId As String, sessionKey As String, tempRoot As String, lockFilePath As String, stream As FileStream)
        _sessionId = sessionId
        _sessionKey = sessionKey
        _tempRoot = tempRoot
        _lockFilePath = lockFilePath
        _tempDir = Path.Combine(tempRoot, sessionKey)
        _tempZipPath = Path.Combine(tempRoot, sessionKey & ".zip")
        _stream = stream
    End Sub

    Public ReadOnly Property SessionId As String
        Get
            Return _sessionId
        End Get
    End Property

    Public ReadOnly Property SessionKey As String
        Get
            Return _sessionKey
        End Get
    End Property

    Public ReadOnly Property TempRoot As String
        Get
            Return _tempRoot
        End Get
    End Property

    Public ReadOnly Property LockFilePath As String
        Get
            Return _lockFilePath
        End Get
    End Property

    Public ReadOnly Property TempDir As String
        Get
            Return _tempDir
        End Get
    End Property

    Public ReadOnly Property TempZipPath As String
        Get
            Return _tempZipPath
        End Get
    End Property

    ''' <summary>
    ''' Attempts to acquire an exclusive session lock for the given update session ID under tempRoot.
    ''' </summary>
    Public Shared Function TryAcquire(tempRoot As String, sessionId As String, installDir As String, ByRef lockHandle As UpdateSessionLock) As Boolean
        lockHandle = Nothing
        If String.IsNullOrWhiteSpace(tempRoot) OrElse String.IsNullOrWhiteSpace(sessionId) Then Return False

        Dim cleanId = sessionId.Trim()
        Dim sessionKey = If(cleanId.StartsWith(UpdateSessionPolicy.UpdatePrefix, StringComparison.OrdinalIgnoreCase),
                            cleanId,
                            UpdateSessionPolicy.UpdatePrefix & cleanId)
        Dim rawId = sessionKey.Substring(UpdateSessionPolicy.UpdatePrefix.Length)
        Dim normTempRoot = Path.GetFullPath(tempRoot.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Dim lockPath = UpdateSessionPolicy.GetSessionLockPathForKey(normTempRoot, sessionKey)

        SyncLock _syncLock
            If _activeSessionKeys.Contains(sessionKey) Then
                Return False
            End If
            _activeSessionKeys.Add(sessionKey)
        End SyncLock

        Dim fs As FileStream = Nothing
        Try
            If Not Directory.Exists(normTempRoot) Then
                Directory.CreateDirectory(normTempRoot)
            End If

            fs = New FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)
            Dim payload = JsonSerializer.Serialize(New Dictionary(Of String, Object) From {
                {"sessionId", rawId},
                {"pid", Environment.ProcessId},
                {"installDir", If(installDir, String.Empty)},
                {"createdUtc", DateTime.UtcNow.ToString("o")}
            })
            Dim bytes = Encoding.UTF8.GetBytes(payload)
            fs.SetLength(0)
            fs.Write(bytes, 0, bytes.Length)
            fs.Flush()

            lockHandle = New UpdateSessionLock(rawId, sessionKey, normTempRoot, lockPath, fs)
            Return True
        Catch
            If fs IsNot Nothing Then
                Try
                    fs.Dispose()
                Catch
                End Try
            End If
            SyncLock _syncLock
                _activeSessionKeys.Remove(sessionKey)
            End SyncLock
            Return False
        End Try
    End Function

    ''' <summary>
    ''' Retries acquiring an existing session lock briefly during caller-to-updater process handoff.
    ''' </summary>
    Public Shared Function TryAcquireWithRetry(tempRoot As String,
                                               sessionId As String,
                                               installDir As String,
                                               ByRef lockHandle As UpdateSessionLock,
                                               Optional maxWaitMs As Integer = 2000) As Boolean
        Dim deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, maxWaitMs))
        Do
            If TryAcquire(tempRoot, sessionId, installDir, lockHandle) Then
                Return True
            End If
            If DateTime.UtcNow >= deadline Then Exit Do
            Thread.Sleep(50)
        Loop
        Return False
    End Function

    ''' <summary>
    ''' Checks whether a session key is currently active in-process or locked by another process on disk.
    ''' </summary>
    Public Shared Function IsSessionActive(tempRoot As String, sessionKey As String) As Boolean
        If String.IsNullOrWhiteSpace(sessionKey) Then Return False
        Dim cleanKey = sessionKey.Trim()

        SyncLock _syncLock
            If _activeSessionKeys.Contains(cleanKey) Then
                Return True
            End If
        End SyncLock

        If String.IsNullOrWhiteSpace(tempRoot) Then Return False
        Dim lockPath = UpdateSessionPolicy.GetSessionLockPathForKey(tempRoot, cleanKey)
        If Not File.Exists(lockPath) Then Return False

        Try
            Using fs As New FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                Return False
            End Using
        Catch ex As IOException
            Return True
        Catch ex As UnauthorizedAccessException
            Return True
        Catch
            Return False
        End Try
    End Function

    ''' <summary>
    ''' Releases the session lock and removes the lock file unless KeepLockFileOnDispose is True.
    ''' </summary>
    Public Sub Dispose() Implements IDisposable.Dispose
        If Interlocked.Exchange(_disposed, 1) <> 0 Then Return

        If _stream IsNot Nothing Then
            Try
                _stream.Dispose()
            Catch
            End Try
            _stream = Nothing
        End If

        If Not KeepLockFileOnDispose Then
            Try
                If File.Exists(_lockFilePath) Then
                    File.Delete(_lockFilePath)
                End If
            Catch
            End Try
        End If

        SyncLock _syncLock
            _activeSessionKeys.Remove(_sessionKey)
        End SyncLock
    End Sub
End Class

''' <summary>
''' Policy and helper routines for safe identification and cleanup of obsolete OTA update sessions (TASK-0086).
''' </summary>
Public Module UpdateSessionPolicy

    Public Const UpdatePrefix As String = "HidaChat_Update_"
    Public Const LegacyPrefix As String = "HidaChat_Update"
    Public ReadOnly DefaultStaleThreshold As TimeSpan = TimeSpan.FromHours(2)

    Private ReadOnly SessionKeyRegex As New Regex(
        "^(HidaChat_Update_\d{8}_\d{6}_[0-9a-fA-F]{8})(?:_.*)?$",
        RegexOptions.IgnoreCase Or RegexOptions.Compiled)

    Private ReadOnly SupportedArtifactExtensions As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        ".zip",
        ".bat",
        ".lock",
        ".tmp"
    }

    ''' <summary>
    ''' Represents a grouped update session identified as obsolete and eligible for cleanup.
    ''' </summary>
    Public Class ObsoleteSessionCandidate
        Public Property SessionKey As String = String.Empty
        Public Property Directories As New List(Of String)()
        Public Property Files As New List(Of String)()
    End Class

    ''' <summary>
    ''' Generates a unique, timestamped update session identifier.
    ''' </summary>
    Public Function CreateSessionId() As String
        Return DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") & "_" & Guid.NewGuid().ToString("N").Substring(0, 8)
    End Function

    ''' <summary>
    ''' Computes the lock file path for a given raw session ID inside tempRoot.
    ''' </summary>
    Public Function GetSessionLockPath(tempRoot As String, sessionId As String) As String
        Dim cleanId = If(sessionId, String.Empty).Trim()
        Dim key = If(cleanId.StartsWith(UpdatePrefix, StringComparison.OrdinalIgnoreCase), cleanId, UpdatePrefix & cleanId)
        Return GetSessionLockPathForKey(tempRoot, key)
    End Function

    ''' <summary>
    ''' Computes the lock file path for a given canonical session key (HidaChat_Update_*) inside tempRoot.
    ''' </summary>
    Public Function GetSessionLockPathForKey(tempRoot As String, sessionKey As String) As String
        Return Path.Combine(tempRoot, sessionKey.Trim() & ".lock")
    End Function

    ''' <summary>
    ''' Extracts the canonical session key from a temporary update directory or artifact file path.
    ''' Strips known artifact extensions and fallback GUID suffixes while preserving legacy session names.
    ''' </summary>
    Public Function ExtractSessionKey(entryPathOrName As String) As String
        If String.IsNullOrWhiteSpace(entryPathOrName) Then Return String.Empty

        Dim trimmed = entryPathOrName.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Dim name = Path.GetFileName(trimmed)
        If String.IsNullOrEmpty(name) Then Return String.Empty

        Dim ext = Path.GetExtension(name)
        If Not String.IsNullOrEmpty(ext) AndAlso SupportedArtifactExtensions.Contains(ext) Then
            name = name.Substring(0, name.Length - ext.Length)
        End If

        Dim m = SessionKeyRegex.Match(name)
        If m.Success Then
            Return m.Groups(1).Value
        End If

        If name.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase) Then
            Return name
        End If

        Return String.Empty
    End Function

    Private Function NormalizePathSafe(pathValue As String) As String
        If String.IsNullOrWhiteSpace(pathValue) Then Return String.Empty
        Try
            Return Path.GetFullPath(pathValue.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Catch
            Return pathValue.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        End Try
    End Function

    ''' <summary>
    ''' Returns True if the entry path or its canonical session key belongs to the current active update session.
    ''' </summary>
    Public Function IsCurrentSessionEntry(entryPath As String,
                                          currentSessionId As String,
                                          currentTempDir As String,
                                          currentTempZipPath As String) As Boolean
        If String.IsNullOrWhiteSpace(entryPath) Then Return False

        Dim normEntry = NormalizePathSafe(entryPath)
        Dim normCurrentDir = NormalizePathSafe(currentTempDir)
        Dim normCurrentZip = NormalizePathSafe(currentTempZipPath)

        If Not String.IsNullOrEmpty(normCurrentDir) AndAlso
           (normEntry.Equals(normCurrentDir, StringComparison.OrdinalIgnoreCase) OrElse
            normEntry.StartsWith(normCurrentDir & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Then
            Return True
        End If

        If Not String.IsNullOrEmpty(normCurrentZip) AndAlso
           normEntry.Equals(normCurrentZip, StringComparison.OrdinalIgnoreCase) Then
            Return True
        End If

        If Not String.IsNullOrWhiteSpace(currentSessionId) Then
            Dim currentKey = ExtractSessionKey(currentSessionId)
            If String.IsNullOrEmpty(currentKey) Then
                currentKey = UpdatePrefix & currentSessionId.Trim()
            End If
            Dim entryKey = ExtractSessionKey(normEntry)
            If Not String.IsNullOrEmpty(entryKey) AndAlso
               entryKey.Equals(currentKey, StringComparison.OrdinalIgnoreCase) Then
                Return True
            End If
        End If

        Return False
    End Function

    ''' <summary>
    ''' Checks whether a file or any file inside a directory is currently open or locked by a process.
    ''' </summary>
    Public Function IsEntryInUse(entryPath As String, isDirectory As Boolean) As Boolean
        If String.IsNullOrWhiteSpace(entryPath) Then Return False
        Try
            If isDirectory Then
                If Not Directory.Exists(entryPath) Then Return False
                For Each filePath In Directory.EnumerateFiles(entryPath, "*", SearchOption.AllDirectories)
                    If IsFileLocked(filePath) Then Return True
                Next
                Return False
            Else
                If Not File.Exists(entryPath) Then Return False
                Return IsFileLocked(entryPath)
            End If
        Catch ex As IOException
            Return True
        Catch ex As UnauthorizedAccessException
            Return True
        Catch
            Return False
        End Try
    End Function

    Private Function IsFileLocked(filePath As String) As Boolean
        Try
            Using fs As New FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                Return False
            End Using
        Catch ex As FileNotFoundException
            Return False
        Catch ex As DirectoryNotFoundException
            Return False
        Catch ex As IOException
            Return True
        Catch ex As UnauthorizedAccessException
            Return True
        Catch
            Return False
        End Try
    End Function

    Private Function IsArtifactStale(entryPath As String, isDirectory As Boolean, cutoffUtc As DateTime) As Boolean
        Try
            If isDirectory Then
                If Not Directory.Exists(entryPath) Then Return False
                Dim di As New DirectoryInfo(entryPath)
                If di.CreationTimeUtc >= cutoffUtc OrElse di.LastWriteTimeUtc >= cutoffUtc Then
                    Return False
                End If
                ' Also ensure no recently written file exists inside the extracted directory.
                For Each filePath In Directory.EnumerateFiles(entryPath, "*", SearchOption.AllDirectories)
                    Dim childInfo As New FileInfo(filePath)
                    If childInfo.CreationTimeUtc >= cutoffUtc OrElse childInfo.LastWriteTimeUtc >= cutoffUtc Then
                        Return False
                    End If
                Next
                Return True
            Else
                If Not File.Exists(entryPath) Then Return False
                Dim fi As New FileInfo(entryPath)
                Return fi.CreationTimeUtc < cutoffUtc AndAlso fi.LastWriteTimeUtc < cutoffUtc
            End If
        Catch
            Return False
        End Try
    End Function

    Private Function IsCandidateStillObsolete(tempRoot As String,
                                              candidate As ObsoleteSessionCandidate,
                                              currentSessionId As String,
                                              currentTempDir As String,
                                              currentTempZipPath As String,
                                              cutoffUtc As DateTime) As Boolean
        If candidate Is Nothing OrElse String.IsNullOrWhiteSpace(candidate.SessionKey) Then Return False

        If UpdateSessionLock.IsSessionActive(tempRoot, candidate.SessionKey) Then
            Return False
        End If

        For Each dirPath In candidate.Directories
            If IsCurrentSessionEntry(dirPath, currentSessionId, currentTempDir, currentTempZipPath) Then Return False
            If Directory.Exists(dirPath) Then
                If Not IsArtifactStale(dirPath, isDirectory:=True, cutoffUtc:=cutoffUtc) Then Return False
                If IsEntryInUse(dirPath, isDirectory:=True) Then Return False
            End If
        Next

        For Each filePath In candidate.Files
            If IsCurrentSessionEntry(filePath, currentSessionId, currentTempDir, currentTempZipPath) Then Return False
            If File.Exists(filePath) Then
                If Not IsArtifactStale(filePath, isDirectory:=False, cutoffUtc:=cutoffUtc) Then Return False
                If IsEntryInUse(filePath, isDirectory:=False) Then Return False
            End If
        Next

        Return True
    End Function

    ''' <summary>
    ''' Scans tempRoot and identifies genuinely obsolete update sessions whose artifacts are older than staleThreshold,
    ''' not part of the current session, and not protected by an active session lock or open file handle.
    ''' </summary>
    Public Function IdentifyObsoleteSessions(tempRoot As String,
                                             currentSessionId As String,
                                             currentTempDir As String,
                                             currentTempZipPath As String,
                                             Optional staleThreshold As TimeSpan? = Nothing,
                                             Optional utcNow As DateTime? = Nothing) As List(Of ObsoleteSessionCandidate)
        Dim results As New List(Of ObsoleteSessionCandidate)()
        If String.IsNullOrWhiteSpace(tempRoot) OrElse Not Directory.Exists(tempRoot) Then Return results

        Dim threshold = If(staleThreshold.HasValue, staleThreshold.Value, DefaultStaleThreshold)
        Dim nowUtc = If(utcNow.HasValue, utcNow.Value, DateTime.UtcNow)
        Dim cutoffUtc = nowUtc.Subtract(threshold)

        Dim grouped As New Dictionary(Of String, ObsoleteSessionCandidate)(StringComparer.OrdinalIgnoreCase)

        Try
            For Each dirPath In Directory.EnumerateDirectories(tempRoot, LegacyPrefix & "*")
                Dim key = ExtractSessionKey(dirPath)
                If String.IsNullOrEmpty(key) Then Continue For
                Dim candidate As ObsoleteSessionCandidate = Nothing
                If Not grouped.TryGetValue(key, candidate) Then
                    candidate = New ObsoleteSessionCandidate With {.SessionKey = key}
                    grouped(key) = candidate
                End If
                candidate.Directories.Add(dirPath)
            Next

            For Each filePath In Directory.EnumerateFiles(tempRoot, LegacyPrefix & "*")
                Dim ext = Path.GetExtension(filePath)
                If String.IsNullOrEmpty(ext) OrElse Not SupportedArtifactExtensions.Contains(ext) Then Continue For

                Dim key = ExtractSessionKey(filePath)
                If String.IsNullOrEmpty(key) Then Continue For
                Dim candidate As ObsoleteSessionCandidate = Nothing
                If Not grouped.TryGetValue(key, candidate) Then
                    candidate = New ObsoleteSessionCandidate With {.SessionKey = key}
                    grouped(key) = candidate
                End If
                candidate.Files.Add(filePath)
            Next
        Catch
            Return results
        End Try

        For Each kvp In grouped
            Dim candidate = kvp.Value
            If IsCandidateStillObsolete(tempRoot, candidate, currentSessionId, currentTempDir, currentTempZipPath, cutoffUtc) Then
                results.Add(candidate)
            End If
        Next

        Return results
    End Function

    ''' <summary>
    ''' Identifies genuinely obsolete update sessions first, optionally invokes beforeDeleteHookAsync,
    ''' and then deletes only sessions that remain unlocked, non-current, and obsolete at deletion time.
    ''' Returns the number of obsolete sessions cleaned up.
    ''' </summary>
    Public Async Function CleanupObsoleteSessionsAsync(tempRoot As String,
                                                       currentSessionId As String,
                                                       currentTempDir As String,
                                                       currentTempZipPath As String,
                                                       Optional staleThreshold As TimeSpan? = Nothing,
                                                       Optional beforeDeleteHookAsync As Func(Of Task) = Nothing,
                                                       Optional cancellationToken As CancellationToken = Nothing) As Task(Of Integer)
        Dim threshold = If(staleThreshold.HasValue, staleThreshold.Value, DefaultStaleThreshold)
        Dim candidates = Await Task.Run(Function()
                                          Return IdentifyObsoleteSessions(
                                              tempRoot:=tempRoot,
                                              currentSessionId:=currentSessionId,
                                              currentTempDir:=currentTempDir,
                                              currentTempZipPath:=currentTempZipPath,
                                              staleThreshold:=threshold)
                                      End Function, cancellationToken).ConfigureAwait(False)

        If candidates.Count = 0 Then Return 0

        If beforeDeleteHookAsync IsNot Nothing Then
            Await beforeDeleteHookAsync().ConfigureAwait(False)
        End If

        cancellationToken.ThrowIfCancellationRequested()

        Return Await Task.Run(Function() As Integer
                                  Dim deletedSessions As Integer = 0
                                  Dim deleteCutoffUtc = DateTime.UtcNow.Subtract(threshold)

                                  For Each candidate In candidates
                                      If cancellationToken.IsCancellationRequested Then Exit For

                                      ' Re-verify lock, current-session exclusion, and age right before deleting (TOCTOU protection).
                                      If Not IsCandidateStillObsolete(tempRoot, candidate, currentSessionId, currentTempDir, currentTempZipPath, deleteCutoffUtc) Then
                                          Continue For
                                      End If

                                      Dim deletedAny As Boolean = False

                                      For Each dirPath In candidate.Directories
                                          Try
                                              If Directory.Exists(dirPath) Then
                                                  Directory.Delete(dirPath, True)
                                                  deletedAny = True
                                              End If
                                          Catch
                                          End Try
                                      Next

                                      ' Delete payload files (.zip, .bat, .tmp) before deleting the .lock file last.
                                      Dim lockFiles As New List(Of String)()
                                      For Each filePath In candidate.Files
                                          If Path.GetExtension(filePath).Equals(".lock", StringComparison.OrdinalIgnoreCase) Then
                                              lockFiles.Add(filePath)
                                              Continue For
                                          End If
                                          Try
                                              If File.Exists(filePath) Then
                                                  File.Delete(filePath)
                                                  deletedAny = True
                                              End If
                                          Catch
                                          End Try
                                      Next

                                      For Each lockFile In lockFiles
                                          Try
                                              If File.Exists(lockFile) AndAlso Not IsFileLocked(lockFile) Then
                                                  File.Delete(lockFile)
                                                  deletedAny = True
                                              End If
                                          Catch
                                          End Try
                                      Next

                                      If deletedAny Then
                                          deletedSessions += 1
                                      End If
                                  Next

                                  Return deletedSessions
                              End Function, cancellationToken).ConfigureAwait(False)
    End Function

    ''' <summary>
    ''' Cleans up an unlocked session lock file associated with a completed update directory or archive.
    ''' </summary>
    Public Sub CleanupSessionLockFile(cleanupDir As String, cleanupZip As String)
        Try
            Dim candidatePath = If(Not String.IsNullOrWhiteSpace(cleanupDir), cleanupDir, cleanupZip)
            If String.IsNullOrWhiteSpace(candidatePath) Then Return

            Dim key = ExtractSessionKey(candidatePath)
            If String.IsNullOrEmpty(key) Then Return

            Dim tempRoot = Path.GetDirectoryName(NormalizePathSafe(candidatePath))
            If String.IsNullOrEmpty(tempRoot) Then Return

            If UpdateSessionLock.IsSessionActive(tempRoot, key) Then Return

            Dim lockPath = GetSessionLockPathForKey(tempRoot, key)
            If File.Exists(lockPath) AndAlso Not IsFileLocked(lockPath) Then
                File.Delete(lockPath)
            End If
        Catch
        End Try
    End Sub

End Module
