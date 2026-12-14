Option Explicit On
Option Strict On

Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.IO
Imports System.Threading
Imports System.Threading.Tasks

''' <summary>
''' Summary counts and inhibition state produced by an off-UI-thread profile cleanup run.
''' </summary>
Public Class ProfileCleanupResult
    Public Property Inhibited As Boolean = False
    Public Property MovedToTrashCount As Integer = 0
    Public Property ExpiredTrashDeletedCount As Integer = 0
    Public Property StagingDeletedCount As Integer = 0
    Public Property FailedDeleteCount As Integer = 0
End Class

''' <summary>
''' Non-blocking, off-UI-thread WebView2 profile cleanup and retry deletion policy (TASK-0096).
''' Ensures directory enumeration, recycle moves, and recursive deletion execute inside Task.Run
''' with progressive backoff retries so large Chromium profiles or transient file locks never freeze the UI.
''' </summary>
Public Module ProfileCleanupPolicy

    Public Const DefaultDeleteMaxAttempts As Integer = 5
    Public Const DefaultBaseDelayMs As Integer = 200
    Public Const DefaultMaxDelayMs As Integer = 3200
    Public Const DefaultTrashRetentionHours As Double = 24.0

    ''' <summary>
    ''' Computes progressive exponential backoff delay in milliseconds for retry attempt <paramref name="attempt"/> (1-based).
    ''' Attempt 1 returns 0 ms; subsequent attempts scale exponentially up to <paramref name="maxDelayMs"/>.
    ''' </summary>
    Public Function ComputeProgressiveBackoffDelayMs(attempt As Integer,
                                                     Optional baseDelayMs As Integer = DefaultBaseDelayMs,
                                                     Optional maxDelayMs As Integer = DefaultMaxDelayMs) As Integer
        If attempt <= 1 Then Return 0
        Dim safeBase = Math.Max(0, baseDelayMs)
        Dim safeMax = Math.Max(safeBase, maxDelayMs)
        If safeBase = 0 Then Return 0

        Dim exponent = Math.Min(attempt - 2, 16)
        Dim scaled = CLng(safeBase) * (1L << exponent)
        Return CInt(Math.Min(CLng(safeMax), scaled))
    End Function

    ''' <summary>
    ''' Recursively deletes a directory strictly off the caller thread / SynchronizationContext
    ''' using progressive backoff retries to tolerate temporary locks from WebView2/Chromium or antivirus scanners.
    ''' </summary>
    Public Function DeleteDirectoryWithRetryAsync(dirPath As String,
                                                Optional maxAttempts As Integer = DefaultDeleteMaxAttempts,
                                                Optional baseDelayMs As Integer = DefaultBaseDelayMs,
                                                Optional maxDelayMs As Integer = DefaultMaxDelayMs,
                                                Optional cancellationToken As CancellationToken = Nothing) As Task(Of Boolean)
        If String.IsNullOrWhiteSpace(dirPath) Then
            Return Task.FromResult(True)
        End If

        Dim attempts = Math.Max(1, maxAttempts)
        Return Task.Run(Async Function() As Task(Of Boolean)
                            If Not Directory.Exists(dirPath) Then
                                Return True
                            End If

                            For attempt As Integer = 1 To attempts
                                cancellationToken.ThrowIfCancellationRequested()

                                If attempt > 1 Then
                                    Dim delayMs = ComputeProgressiveBackoffDelayMs(attempt, baseDelayMs, maxDelayMs)
                                    If delayMs > 0 Then
                                        Await Task.Delay(delayMs, cancellationToken).ConfigureAwait(False)
                                    End If
                                End If

                                Try
                                    If Directory.Exists(dirPath) Then
                                        Directory.Delete(dirPath, recursive:=True)
                                    End If
                                    Debug.WriteLine($"DeleteDirectoryWithRetryAsync: deleted '{dirPath}' (attempt {attempt}/{attempts})")
                                    Return True
                                Catch ex As OperationCanceledException
                                    Throw
                                Catch ex As Exception
                                    Debug.WriteLine($"DeleteDirectoryWithRetryAsync: attempt {attempt}/{attempts} failed for '{dirPath}': {ex.Message}")
                                End Try
                            Next

                            Return Not Directory.Exists(dirPath)
                        End Function, cancellationToken)
    End Function

    ''' <summary>
    ''' Returns True if a root-level WV2Profile_* directory name represents an anonymous orphan,
    ''' migration snapshot, or safety backup that must not be moved by orphan cleanup.
    ''' </summary>
    Public Function IsProtectedRootProfileDirectoryName(dirName As String) As Boolean
        If String.IsNullOrWhiteSpace(dirName) Then Return True
        Return dirName.Equals(ProfileIsolationPolicy.LegacyProfilePrefix, StringComparison.OrdinalIgnoreCase) OrElse
               dirName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) OrElse
               dirName.Contains(".bak_", StringComparison.OrdinalIgnoreCase) OrElse
               dirName.EndsWith("_Snapshot", StringComparison.OrdinalIgnoreCase) OrElse
               dirName.EndsWith(".previous", StringComparison.OrdinalIgnoreCase) OrElse
               dirName.EndsWith(".migrated", StringComparison.OrdinalIgnoreCase) OrElse
               dirName.Contains(".incoming-", StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Deletes expired directories inside data/webview/_trash/ strictly off the UI thread with progressive backoff retries.
    ''' </summary>
    Public Function CleanupExpiredTrashAsync(sharedDir As String,
                                             Optional retentionHours As Double = DefaultTrashRetentionHours,
                                             Optional maxAttempts As Integer = DefaultDeleteMaxAttempts,
                                             Optional baseDelayMs As Integer = DefaultBaseDelayMs,
                                             Optional maxDelayMs As Integer = DefaultMaxDelayMs,
                                             Optional cancellationToken As CancellationToken = Nothing) As Task(Of Integer)
        If String.IsNullOrWhiteSpace(sharedDir) Then
            Return Task.FromResult(0)
        End If

        Dim trashDir = Path.Combine(sharedDir, "_trash")
        Dim retention = TimeSpan.FromHours(Math.Max(0.0, retentionHours))

        Return Task.Run(Async Function() As Task(Of Integer)
                            Dim deletedCount As Integer = 0
                            If Not Directory.Exists(trashDir) Then
                                Return 0
                            End If

                            Dim nowUtc = DateTime.UtcNow
                            For Each trashItem In Directory.EnumerateDirectories(trashDir)
                                cancellationToken.ThrowIfCancellationRequested()
                                Try
                                    Dim dirInfo As New DirectoryInfo(trashItem)
                                    If (nowUtc - dirInfo.LastWriteTimeUtc) > retention Then
                                        Debug.WriteLine($"CleanupExpiredTrashAsync: deleting expired trash entry '{trashItem}'")
                                        If Await DeleteDirectoryWithRetryAsync(trashItem,
                                                                               maxAttempts:=maxAttempts,
                                                                               baseDelayMs:=baseDelayMs,
                                                                               maxDelayMs:=maxDelayMs,
                                                                               cancellationToken:=cancellationToken).ConfigureAwait(False) Then
                                            deletedCount += 1
                                        End If
                                    End If
                                Catch ex As OperationCanceledException
                                    Throw
                                Catch exTrash As Exception
                                    Debug.WriteLine($"CleanupExpiredTrashAsync: error deleting '{trashItem}': {exTrash.Message}")
                                End Try
                            Next

                            Return deletedCount
                        End Function, cancellationToken)
    End Function

    ''' <summary>
    ''' Performs full off-UI-thread enumeration, non-destructive recycle moves to _trash/,
    ''' expired trash purge, and retry-based deletion of unreferenced local staging profiles.
    ''' All account identifier collections are snapshotted on the caller thread before entering Task.Run.
    ''' </summary>
    Public Function CleanupUnusedProfilesAsync(sharedDir As String,
                                               activeIds As IEnumerable(Of String),
                                               Optional activeProfileNames As IEnumerable(Of String) = Nothing,
                                               Optional activeNativeFolderNames As IEnumerable(Of String) = Nothing,
                                               Optional loadFailed As Boolean = False,
                                               Optional isRunningOnNetwork As Boolean = False,
                                               Optional localStagingBaseDir As String = Nothing,
                                               Optional trashRetentionHours As Double = DefaultTrashRetentionHours,
                                               Optional maxDeleteAttempts As Integer = DefaultDeleteMaxAttempts,
                                               Optional baseDeleteDelayMs As Integer = DefaultBaseDelayMs,
                                               Optional maxDeleteDelayMs As Integer = DefaultMaxDelayMs,
                                               Optional cancellationToken As CancellationToken = Nothing) As Task(Of ProfileCleanupResult)
        If AccountLoadSafetyPolicy.ShouldInhibitCleanup(loadFailed) Then
            AppLogger.LogApp("[CLEANUP_INHIBITED] Profile cleanup inhibited because load failed (_loadFailed=True).")
            Return Task.FromResult(New ProfileCleanupResult With {.Inhibited = True})
        End If

        ' Snapshot all caller-owned collections synchronously before spawning background work
        ' so UI collection mutations can never cause cross-thread enumeration exceptions.
        Dim activeIdSet As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Dim activeProfileNameSet As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Dim activeNativeFolderSet As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

        If activeIds IsNot Nothing Then
            For Each id In activeIds
                If Not String.IsNullOrWhiteSpace(id) Then
                    activeIdSet.Add(id)
                    activeProfileNameSet.Add(ProfileIsolationPolicy.GetSafeProfileName(id))
                    activeNativeFolderSet.Add(ProfileIsolationPolicy.GetNativeProfileFolderName(id))
                End If
            Next
        End If

        If activeProfileNames IsNot Nothing Then
            For Each pName In activeProfileNames
                If Not String.IsNullOrWhiteSpace(pName) Then
                    activeProfileNameSet.Add(pName)
                End If
            Next
        End If

        If activeNativeFolderNames IsNot Nothing Then
            For Each folderName In activeNativeFolderNames
                If Not String.IsNullOrWhiteSpace(folderName) Then
                    activeNativeFolderSet.Add(folderName)
                End If
            Next
        End If

        Return Task.Run(Async Function() As Task(Of ProfileCleanupResult)
                            Dim result As New ProfileCleanupResult()
                            Try
                                If Not String.IsNullOrWhiteSpace(sharedDir) AndAlso Directory.Exists(sharedDir) Then
                                    Dim trashDir = Path.Combine(sharedDir, "_trash")

                                    ' 1. Move unreferenced legacy WV2Profile_* folders to _trash/
                                    For Each profileDir In Directory.EnumerateDirectories(sharedDir, ProfileIsolationPolicy.LegacyProfilePrefix & "*")
                                        cancellationToken.ThrowIfCancellationRequested()
                                        Dim dirName = Path.GetFileName(profileDir)
                                        If IsProtectedRootProfileDirectoryName(dirName) Then
                                            Continue For
                                        End If

                                        If dirName.StartsWith(ProfileIsolationPolicy.LegacyProfilePrefix, StringComparison.OrdinalIgnoreCase) Then
                                            Dim profileId = dirName.Substring(ProfileIsolationPolicy.LegacyProfilePrefix.Length)
                                            If Not String.IsNullOrEmpty(profileId) AndAlso Not activeIdSet.Contains(profileId) Then
                                                If TryMoveDirectoryToTrash(profileDir, trashDir) Then
                                                    result.MovedToTrashCount += 1
                                                End If
                                            End If
                                        End If
                                    Next

                                    ' 1b. Move unreferenced native profiles inside EBWebView/ to _trash/
                                    Dim ebDir = Path.Combine(sharedDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
                                    If Directory.Exists(ebDir) Then
                                        For Each pDir In Directory.EnumerateDirectories(ebDir)
                                            cancellationToken.ThrowIfCancellationRequested()
                                            Dim dName = Path.GetFileName(pDir)
                                            If IsNativeProfileUnreferenced(dName, activeIdSet, activeProfileNameSet, activeNativeFolderSet) Then
                                                If TryMoveDirectoryToTrash(pDir, trashDir) Then
                                                    result.MovedToTrashCount += 1
                                                End If
                                            End If
                                        Next
                                    End If

                                    ' 2. Purge expired items (> retentionHours) in _trash/ with progressive-backoff retries
                                    If Directory.Exists(trashDir) Then
                                        Dim nowUtc = DateTime.UtcNow
                                        Dim retention = TimeSpan.FromHours(Math.Max(0.0, trashRetentionHours))
                                        For Each trashItem In Directory.EnumerateDirectories(trashDir)
                                            cancellationToken.ThrowIfCancellationRequested()
                                            Try
                                                Dim dirInfo As New DirectoryInfo(trashItem)
                                                If (nowUtc - dirInfo.LastWriteTimeUtc) > retention Then
                                                    Debug.WriteLine($"CleanupUnusedProfilesAsync: deleting expired trash item '{trashItem}'")
                                                    If Await DeleteDirectoryWithRetryAsync(trashItem,
                                                                                           maxAttempts:=maxDeleteAttempts,
                                                                                           baseDelayMs:=baseDeleteDelayMs,
                                                                                           maxDelayMs:=maxDeleteDelayMs,
                                                                                           cancellationToken:=cancellationToken).ConfigureAwait(False) Then
                                                        result.ExpiredTrashDeletedCount += 1
                                                    Else
                                                        result.FailedDeleteCount += 1
                                                    End If
                                                End If
                                            Catch ex As OperationCanceledException
                                                Throw
                                            Catch exTrash As Exception
                                                Debug.WriteLine($"CleanupUnusedProfilesAsync: error purging trash item '{trashItem}': {exTrash.Message}")
                                            End Try
                                        Next
                                    End If
                                End If

                                ' 3. Clean unreferenced local network staging profiles off the UI thread with retry backoff
                                If isRunningOnNetwork AndAlso Not String.IsNullOrWhiteSpace(localStagingBaseDir) AndAlso Directory.Exists(localStagingBaseDir) Then
                                    For Each localProfileDir In Directory.EnumerateDirectories(localStagingBaseDir, ProfileIsolationPolicy.LegacyProfilePrefix & "*")
                                        cancellationToken.ThrowIfCancellationRequested()
                                        Dim dirName = Path.GetFileName(localProfileDir)
                                        If IsProtectedRootProfileDirectoryName(dirName) Then
                                            Continue For
                                        End If

                                        If dirName.StartsWith(ProfileIsolationPolicy.LegacyProfilePrefix, StringComparison.OrdinalIgnoreCase) Then
                                            Dim profileId = dirName.Substring(ProfileIsolationPolicy.LegacyProfilePrefix.Length)
                                            If Not String.IsNullOrEmpty(profileId) AndAlso Not activeIdSet.Contains(profileId) Then
                                                If Await DeleteDirectoryWithRetryAsync(localProfileDir,
                                                                                       maxAttempts:=maxDeleteAttempts,
                                                                                       baseDelayMs:=baseDeleteDelayMs,
                                                                                       maxDelayMs:=maxDeleteDelayMs,
                                                                                       cancellationToken:=cancellationToken).ConfigureAwait(False) Then
                                                    result.StagingDeletedCount += 1
                                                    Debug.WriteLine($"CleanupUnusedProfilesAsync: deleted orphan local staging '{localProfileDir}'")
                                                Else
                                                    result.FailedDeleteCount += 1
                                                End If
                                            End If
                                        End If
                                    Next

                                    Dim stagingEbDir = Path.Combine(localStagingBaseDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
                                    If Directory.Exists(stagingEbDir) Then
                                        For Each pDir In Directory.EnumerateDirectories(stagingEbDir)
                                            cancellationToken.ThrowIfCancellationRequested()
                                            Dim dName = Path.GetFileName(pDir)
                                            If IsNativeProfileUnreferenced(dName, activeIdSet, activeProfileNameSet, activeNativeFolderSet) Then
                                                If Await DeleteDirectoryWithRetryAsync(pDir,
                                                                                       maxAttempts:=maxDeleteAttempts,
                                                                                       baseDelayMs:=baseDeleteDelayMs,
                                                                                       maxDelayMs:=maxDeleteDelayMs,
                                                                                       cancellationToken:=cancellationToken).ConfigureAwait(False) Then
                                                    result.StagingDeletedCount += 1
                                                    Debug.WriteLine($"CleanupUnusedProfilesAsync: deleted orphan native local staging '{pDir}'")
                                                Else
                                                    result.FailedDeleteCount += 1
                                                End If
                                            End If
                                        Next
                                    End If
                                End If
                            Catch ex As OperationCanceledException
                                Throw
                            Catch ex As Exception
                                Debug.WriteLine($"CleanupUnusedProfilesAsync error: {ex.Message}")
                            End Try
                            Return result
                        End Function, cancellationToken)
    End Function

    Private Function IsNativeProfileUnreferenced(dirName As String,
                                                 activeIdSet As HashSet(Of String),
                                                 activeProfileNameSet As HashSet(Of String),
                                                 activeNativeFolderSet As HashSet(Of String)) As Boolean
        If Not ProfileIsolationPolicy.IsNativeAccountProfileDirectory(dirName) Then
            Return False
        End If

        Dim extractedId = ProfileIsolationPolicy.ExtractAccountIdFromProfileDirectory(dirName)
        Dim safeName = ProfileIsolationPolicy.GetSafeProfileName(extractedId)
        Return Not (activeIdSet.Contains(extractedId) OrElse
                    activeProfileNameSet.Contains(safeName) OrElse
                    activeProfileNameSet.Contains(dirName) OrElse
                    activeNativeFolderSet.Contains(dirName))
    End Function

    Private Function TryMoveDirectoryToTrash(sourceDir As String, trashDir As String) As Boolean
        Try
            If Not Directory.Exists(trashDir) Then
                Directory.CreateDirectory(trashDir)
            End If

            Dim dirName = Path.GetFileName(sourceDir)
            Dim timeStamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")
            Dim trashDest = Path.Combine(trashDir, $"{dirName}_{timeStamp}")
            If Directory.Exists(trashDest) Then
                trashDest = $"{trashDest}_{Guid.NewGuid().ToString("N").Substring(0, 4)}"
            End If

            Directory.Move(sourceDir, trashDest)
            Debug.WriteLine($"CleanupUnusedProfilesAsync: moved unreferenced profile to trash: {sourceDir} -> {trashDest}")
            Return True
        Catch exMove As Exception
            Debug.WriteLine($"CleanupUnusedProfilesAsync: failed moving '{sourceDir}' to trash: {exMove.Message}")
            Return False
        End Try
    End Function

End Module
