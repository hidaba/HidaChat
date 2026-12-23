Imports System
Imports System.IO
Imports System.IO.Compression
Imports System.Text.RegularExpressions
Imports System.Threading

''' <summary>
''' Safety backup and automatic rollback policy for OTA updates (TASK-0119, TASK-0144).
''' Creates a single compressed ZIP safety backup of existing installation binaries before file replacement,
''' retains only the latest previous backup by pruning obsolete archives and legacy backup directories,
''' restores previous binaries upon copy failure, and strictly excludes user data ('data/') and 'backup/'
''' to prevent recursive backup nesting and preserve 100% portability.
''' </summary>
Public Class UpdateBackupPolicy

    ''' <summary>
    ''' Relative directory name used to store the portable previous-version backup archive.
    ''' </summary>
    Public Const BackupFolderName As String = "backup"

    ''' <summary>
    ''' Filename prefix for compressed backup archives stored in the backup directory.
    ''' </summary>
    Public Const BackupZipPrefix As String = "HidaChat-backup-"

    ''' <summary>
    ''' Returns the canonical portable backup directory path inside the installation directory.
    ''' </summary>
    Public Shared Function GetBackupDirectory(installDir As String) As String
        If String.IsNullOrWhiteSpace(installDir) Then Return String.Empty
        Return Path.Combine(installDir, BackupFolderName)
    End Function

    ''' <summary>
    ''' Checks whether a relative path belongs to the user data or version control directory.
    ''' </summary>
    Public Shared Function IsUserDataPath(relativePath As String) As Boolean
        If String.IsNullOrWhiteSpace(relativePath) Then Return False
        Dim norm = relativePath.Trim().Replace("/"c, Path.DirectorySeparatorChar)
        Return norm.Equals("data", StringComparison.OrdinalIgnoreCase) OrElse
               norm.StartsWith("data" & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) OrElse
               norm.Equals(".git", StringComparison.OrdinalIgnoreCase) OrElse
               norm.StartsWith(".git" & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Checks whether a relative path belongs to the backup directory to prevent recursive backup nesting.
    ''' </summary>
    Public Shared Function IsBackupPath(relativePath As String) As Boolean
        If String.IsNullOrWhiteSpace(relativePath) Then Return False
        Dim norm = relativePath.Trim().Replace("/"c, Path.DirectorySeparatorChar)
        Return norm.Equals(BackupFolderName, StringComparison.OrdinalIgnoreCase) OrElse
               norm.StartsWith(BackupFolderName & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Checks whether a relative directory path must be excluded from backup, update copy, and rollback.
    ''' </summary>
    Public Shared Function IsExcludedDirectory(relativePath As String) As Boolean
        Return IsUserDataPath(relativePath) OrElse IsBackupPath(relativePath)
    End Function

    ''' <summary>
    ''' Checks whether a file should be excluded from backup and rollback (user data, backup folder, logs, temporary files, updater scripts).
    ''' </summary>
    Public Shared Function ShouldExcludeFile(relativePath As String) As Boolean
        If IsExcludedDirectory(relativePath) Then Return True
        Dim fileName = Path.GetFileName(relativePath)
        If fileName.StartsWith("update_", StringComparison.OrdinalIgnoreCase) OrElse
           fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) OrElse
           fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) OrElse
           fileName.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) OrElse
           fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) OrElse
           fileName.Equals(".update_log.txt", StringComparison.OrdinalIgnoreCase) OrElse
           fileName.Equals("updates.log", StringComparison.OrdinalIgnoreCase) Then
            Return True
        End If
        Return False
    End Function

    ''' <summary>
    ''' Reads the currently installed version marker from '.app_version' inside installDir, if present.
    ''' </summary>
    Public Shared Function ReadInstalledVersion(installDir As String) As String
        If String.IsNullOrWhiteSpace(installDir) Then Return String.Empty
        Try
            Dim markerPath = Path.Combine(installDir, ".app_version")
            If File.Exists(markerPath) Then
                Return File.ReadAllText(markerPath).Trim()
            End If
        Catch
        End Try
        Return String.Empty
    End Function

    ''' <summary>
    ''' Builds a deterministic, filesystem-safe ZIP filename for the previous-version backup.
    ''' </summary>
    Public Shared Function BuildBackupZipFileName(previousVersion As String, Optional timestampUtc As DateTime? = Nothing) As String
        Dim ts = If(timestampUtc.HasValue, timestampUtc.Value, DateTime.UtcNow).ToString("yyyyMMdd-HHmmss")
        Dim cleanVersion = If(previousVersion, String.Empty).Trim()
        If Not String.IsNullOrWhiteSpace(cleanVersion) Then
            cleanVersion = Regex.Replace(cleanVersion, "[^A-Za-z0-9\.\-_]", String.Empty)
            cleanVersion = cleanVersion.Trim("."c, "-"c, "_"c)
        End If

        If String.IsNullOrWhiteSpace(cleanVersion) Then
            Return $"{BackupZipPrefix}{ts}.zip"
        End If

        If Not cleanVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase) Then
            cleanVersion = "v" & cleanVersion
        End If
        Return $"{BackupZipPrefix}{cleanVersion}-{ts}.zip"
    End Function

    ''' <summary>
    ''' Creates a single compressed ZIP safety backup of installation binaries inside backupRootDir,
    ''' strictly excluding user data ('data/'), '.git/', 'backup/', and temporary scripts.
    ''' After the new ZIP archive is atomically finalized, all obsolete backup archives, temporary files,
    ''' and legacy loose backup folders/files in backupRootDir are deleted so only the latest previous backup remains.
    ''' </summary>
    Public Shared Function CreateSafetyBackupZip(installDir As String,
                                                 Optional backupRootDir As String = Nothing,
                                                 Optional previousVersion As String = Nothing,
                                                 Optional timestampUtc As DateTime? = Nothing) As String
        If String.IsNullOrWhiteSpace(installDir) OrElse Not Directory.Exists(installDir) Then
            Return String.Empty
        End If

        Dim resolvedBackupRoot = If(String.IsNullOrWhiteSpace(backupRootDir), GetBackupDirectory(installDir), backupRootDir)
        If Not Directory.Exists(resolvedBackupRoot) Then
            Directory.CreateDirectory(resolvedBackupRoot)
        End If

        Dim resolvedVersion = If(String.IsNullOrWhiteSpace(previousVersion), ReadInstalledVersion(installDir), previousVersion)
        Dim zipFileName = BuildBackupZipFileName(resolvedVersion, timestampUtc)
        Dim finalZipPath = Path.Combine(resolvedBackupRoot, zipFileName)
        Dim tempZipPath = finalZipPath & ".tmp"

        If File.Exists(tempZipPath) Then
            Try
                File.Delete(tempZipPath)
            Catch
            End Try
        End If

        Try
            Using archive = ZipFile.Open(tempZipPath, ZipArchiveMode.Create)
                Dim allFiles = Directory.GetFiles(installDir, "*", SearchOption.AllDirectories)
                For Each filePath In allFiles
                    Dim relFile = Path.GetRelativePath(installDir, filePath)
                    If ShouldExcludeFile(relFile) Then Continue For

                    Dim entryName = relFile.Replace("\"c, "/"c)
                    For attempt As Integer = 1 To 5
                        Try
                            Dim entry = archive.CreateEntry(entryName, CompressionLevel.Optimal)
                            Using srcStream = New FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                                Using dstStream = entry.Open()
                                    srcStream.CopyTo(dstStream)
                                End Using
                            End Using
                            Exit For
                        Catch ex As Exception
                            If attempt = 5 Then Throw
                            Thread.Sleep(100)
                        End Try
                    Next
                Next
            End Using

            File.Move(tempZipPath, finalZipPath, overwrite:=True)
        Catch
            Try
                If File.Exists(tempZipPath) Then File.Delete(tempZipPath)
            Catch
            End Try
            Throw
        End Try

        ' Retain only the newly created backup ZIP and remove all obsolete archives and legacy loose files/folders.
        PruneObsoleteBackups(resolvedBackupRoot, finalZipPath)

        Return finalZipPath
    End Function

    ''' <summary>
    ''' Deletes all obsolete backup archives, temporary files, and legacy loose directories/files
    ''' inside backupRootDir, keeping only keepZipPath when specified.
    ''' </summary>
    Public Shared Function PruneObsoleteBackups(backupRootDir As String, Optional keepZipPath As String = Nothing) As Integer
        If String.IsNullOrWhiteSpace(backupRootDir) OrElse Not Directory.Exists(backupRootDir) Then Return 0

        Dim normalizedKeep = If(String.IsNullOrWhiteSpace(keepZipPath), String.Empty, Path.GetFullPath(keepZipPath))
        Dim removedCount As Integer = 0

        For Each dirPath In Directory.GetDirectories(backupRootDir)
            Try
                Directory.Delete(dirPath, recursive:=True)
                removedCount += 1
            Catch
            End Try
        Next

        For Each filePath In Directory.GetFiles(backupRootDir)
            Dim fullPath = Path.GetFullPath(filePath)
            If Not String.IsNullOrEmpty(normalizedKeep) AndAlso
               fullPath.Equals(normalizedKeep, StringComparison.OrdinalIgnoreCase) Then
                Continue For
            End If

            Try
                File.Delete(fullPath)
                removedCount += 1
            Catch
            End Try
        Next

        Return removedCount
    End Function

    ''' <summary>
    ''' Restores original binaries from a compressed safety backup ZIP to installDir,
    ''' strictly preserving user data ('data/') and 'backup/' and defending against path traversal.
    ''' </summary>
    Public Shared Sub RestoreFromSafetyBackupZip(backupZipPath As String, installDir As String)
        If String.IsNullOrWhiteSpace(backupZipPath) OrElse Not File.Exists(backupZipPath) Then
            Throw New FileNotFoundException($"Backup archive not found: '{backupZipPath}'", backupZipPath)
        End If
        If Not Directory.Exists(installDir) Then Directory.CreateDirectory(installDir)

        Dim fullInstallRoot = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) & Path.DirectorySeparatorChar

        Using archive = ZipFile.OpenRead(backupZipPath)
            For Each entry In archive.Entries
                If String.IsNullOrEmpty(entry.FullName) Then Continue For

                Dim relPath = entry.FullName.Replace("/"c, Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar)
                If String.IsNullOrWhiteSpace(relPath) Then Continue For
                If IsExcludedDirectory(relPath) Then Continue For

                ' Skip directory-only entries after ensuring safe path handling.
                If entry.FullName.EndsWith("/"c) OrElse entry.FullName.EndsWith("\"c) Then
                    Continue For
                End If
                If ShouldExcludeFile(relPath) Then Continue For

                Dim targetFilePath = Path.GetFullPath(Path.Combine(installDir, relPath))
                If Not targetFilePath.StartsWith(fullInstallRoot, StringComparison.OrdinalIgnoreCase) Then
                    Throw New IOException($"Unsafe path detected in backup archive: '{entry.FullName}'")
                End If

                Dim targetFileDir = Path.GetDirectoryName(targetFilePath)
                If Not String.IsNullOrEmpty(targetFileDir) AndAlso Not Directory.Exists(targetFileDir) Then
                    Directory.CreateDirectory(targetFileDir)
                End If

                For attempt As Integer = 1 To 10
                    Try
                        Using srcStream = entry.Open()
                            Using dstStream = New FileStream(targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None)
                                srcStream.CopyTo(dstStream)
                            End Using
                        End Using
                        Exit For
                    Catch ex As Exception
                        If attempt = 10 Then Throw
                        Thread.Sleep(150)
                    End Try
                Next
            Next
        End Using
    End Sub

    ''' <summary>
    ''' Creates a safety backup of all installation binaries from installDir to backupDir.
    ''' Strictly excludes user data ('data/'), '.git/', 'backup/', and temporary update scripts.
    ''' </summary>
    Public Shared Sub CreateSafetyBackup(installDir As String, backupDir As String)
        If Not Directory.Exists(installDir) Then Return
        If Directory.Exists(backupDir) Then
            DeleteSafetyBackup(backupDir)
        End If
        Directory.CreateDirectory(backupDir)

        Dim allDirs = Directory.GetDirectories(installDir, "*", SearchOption.AllDirectories)
        For Each dirPath In allDirs
            Dim relDir = Path.GetRelativePath(installDir, dirPath)
            If IsExcludedDirectory(relDir) Then Continue For

            Dim targetDir = Path.Combine(backupDir, relDir)
            If Not Directory.Exists(targetDir) Then Directory.CreateDirectory(targetDir)
        Next

        Dim allFiles = Directory.GetFiles(installDir, "*", SearchOption.AllDirectories)
        For Each filePath In allFiles
            Dim relFile = Path.GetRelativePath(installDir, filePath)
            If ShouldExcludeFile(relFile) Then Continue For

            Dim targetFilePath = Path.Combine(backupDir, relFile)
            Dim targetFileDir = Path.GetDirectoryName(targetFilePath)
            If Not Directory.Exists(targetFileDir) Then Directory.CreateDirectory(targetFileDir)

            For attempt As Integer = 1 To 5
                Try
                    File.Copy(filePath, targetFilePath, overwrite:=True)
                    Exit For
                Catch ex As Exception
                    If attempt = 5 Then Throw
                    Thread.Sleep(100)
                End Try
            Next
        Next
    End Sub

    ''' <summary>
    ''' Restores original binaries from backupPath (ZIP archive or legacy directory) to installDir,
    ''' strictly preserving user data ('data/') and 'backup/'.
    ''' </summary>
    Public Shared Sub RestoreFromSafetyBackup(backupPath As String, installDir As String)
        If Not String.IsNullOrWhiteSpace(backupPath) AndAlso
           backupPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) AndAlso
           File.Exists(backupPath) Then
            RestoreFromSafetyBackupZip(backupPath, installDir)
            Return
        End If

        If Not Directory.Exists(backupPath) Then
            Throw New DirectoryNotFoundException($"Backup directory not found: '{backupPath}'")
        End If
        If Not Directory.Exists(installDir) Then Directory.CreateDirectory(installDir)

        Dim allDirs = Directory.GetDirectories(backupPath, "*", SearchOption.AllDirectories)
        For Each dirPath In allDirs
            Dim relDir = Path.GetRelativePath(backupPath, dirPath)
            If IsExcludedDirectory(relDir) Then Continue For

            Dim targetDir = Path.Combine(installDir, relDir)
            If Not Directory.Exists(targetDir) Then Directory.CreateDirectory(targetDir)
        Next

        Dim allFiles = Directory.GetFiles(backupPath, "*", SearchOption.AllDirectories)
        For Each filePath In allFiles
            Dim relFile = Path.GetRelativePath(backupPath, filePath)
            If ShouldExcludeFile(relFile) Then Continue For

            Dim targetFilePath = Path.Combine(installDir, relFile)
            Dim targetFileDir = Path.GetDirectoryName(targetFilePath)
            If Not Directory.Exists(targetFileDir) Then Directory.CreateDirectory(targetFileDir)

            For attempt As Integer = 1 To 10
                Try
                    File.Copy(filePath, targetFilePath, overwrite:=True)
                    Exit For
                Catch ex As Exception
                    If attempt = 10 Then Throw
                    Thread.Sleep(150)
                End Try
            Next
        Next
    End Sub

    ''' <summary>
    ''' Safely deletes a temporary backup directory or archive file.
    ''' </summary>
    Public Shared Sub DeleteSafetyBackup(backupPath As String)
        If String.IsNullOrWhiteSpace(backupPath) Then Return
        Try
            If File.Exists(backupPath) Then
                File.Delete(backupPath)
            ElseIf Directory.Exists(backupPath) Then
                Directory.Delete(backupPath, recursive:=True)
            End If
        Catch
        End Try
    End Sub

End Class
