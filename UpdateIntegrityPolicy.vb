Option Explicit On
Option Strict On

Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.Linq
Imports System.Security.Cryptography
Imports System.Text.RegularExpressions
Imports System.Threading.Tasks

''' <summary>
''' Outcome of an OTA update SHA-256 integrity verification check.
''' </summary>
Public Enum IntegrityCheckStatus
    Verified = 0
    MissingChecksum = 1
    ChecksumMismatch = 2
End Enum

''' <summary>
''' Structured result of comparing a downloaded update package against an expected SHA-256 checksum.
''' Enforces a strict Fail-Closed policy: installation is allowed only when Status is Verified.
''' </summary>
Public NotInheritable Class IntegrityVerificationResult
    Public Property Status As IntegrityCheckStatus
    Public Property ExpectedHash As String = String.Empty
    Public Property ComputedHash As String = String.Empty

    Public ReadOnly Property IsAllowed As Boolean
        Get
            Return Status = IntegrityCheckStatus.Verified
        End Get
    End Property
End Class

''' <summary>
''' Selected primary ZIP archive and ordered candidate checksum asset URLs from a GitHub release.
''' </summary>
Public NotInheritable Class ReleaseAssetSelection
    Public Property ZipUrl As String = String.Empty
    Public Property ZipFileName As String = String.Empty
    Public Property ChecksumAssetUrls As New List(Of String)()
End Class

''' <summary>
''' Policy and helpers for Fail-Closed SHA-256 integrity verification of OTA update packages (TASK-0093).
''' </summary>
Public Module UpdateIntegrityPolicy

    Private ReadOnly Exact64HexRegex As New Regex("(?<![a-fA-F0-9])[a-fA-F0-9]{64}(?![a-fA-F0-9])", RegexOptions.Compiled)
    Private ReadOnly Whole64HexRegex As New Regex("^[a-fA-F0-9]{64}$", RegexOptions.Compiled)

    ' BSD / OpenSSL format: "SHA256 (./file.zip) = <64-hex>" or "SHA-256 (file.zip): <64-hex>"
    Private ReadOnly BsdChecksumRegex As New Regex(
        "^(?:SHA-?256)\s*\(\s*(?<file>[^\)]+?)\s*\)\s*[:=]\s*`?(?<hash>[a-fA-F0-9]{64})`?(?![a-fA-F0-9])\s*$",
        RegexOptions.IgnoreCase Or RegexOptions.Compiled)

    ' Standard GNU coreutils / sha256sum format: "<64-hex>  *./file.zip" or "<64-hex> file.zip"
    Private ReadOnly StandardChecksumRegex As New Regex(
        "^`?(?<hash>[a-fA-F0-9]{64})`?(?![a-fA-F0-9])\s+(?<file>.+?)\s*$",
        RegexOptions.IgnoreCase Or RegexOptions.Compiled)

    ' Reversed / labeled format: "./file.zip: <64-hex>", "file.zip = <64-hex>", "SHA-256: <64-hex>"
    Private ReadOnly ReversedChecksumRegex As New Regex(
        "^(?<label>[^:\r\n=]+?)\s*[:=\-]\s*`?(?<hash>[a-fA-F0-9]{64})`?(?![a-fA-F0-9])\s*$",
        RegexOptions.IgnoreCase Or RegexOptions.Compiled)

    Private ReadOnly ChecksumLabelNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        "sha256",
        "sha-256",
        "sha256sum",
        "sha-256sum",
        "checksum",
        "sha256 checksum",
        "sha-256 checksum",
        "digest",
        "sha256 digest",
        "sha-256 digest",
        "hash",
        "sha256 hash",
        "sha-256 hash"
    }

    Private ReadOnly NonChecksumLabelNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        "commit",
        "git commit",
        "parent",
        "tree",
        "revision",
        "rev",
        "object",
        "build",
        "build id",
        "ref",
        "id",
        "tag"
    }

    Private Function StripFormattingWrappers(value As String) As String
        If String.IsNullOrWhiteSpace(value) Then Return String.Empty
        Dim cleaned = value.Trim().TrimStart(ChrW(&HFEFF))

        ' Repeatedly unwrap surrounding quotes, backticks, and markdown bold markers (** or __).
        Dim changed As Boolean
        Do
            changed = False
            Dim before = cleaned
            cleaned = cleaned.Trim()

            If cleaned.Length >= 2 AndAlso (
                (cleaned.StartsWith(""""c) AndAlso cleaned.EndsWith(""""c)) OrElse
                (cleaned.StartsWith("'"c) AndAlso cleaned.EndsWith("'"c)) OrElse
                (cleaned.StartsWith("`"c) AndAlso cleaned.EndsWith("`"c))
            ) Then
                cleaned = cleaned.Substring(1, cleaned.Length - 2).Trim()
            End If

            If cleaned.Length >= 4 AndAlso (
                (cleaned.StartsWith("**") AndAlso cleaned.EndsWith("**")) OrElse
                (cleaned.StartsWith("__") AndAlso cleaned.EndsWith("__"))
            ) Then
                cleaned = cleaned.Substring(2, cleaned.Length - 4).Trim()
            End If

            If Not String.Equals(cleaned, before, StringComparison.Ordinal) Then
                changed = True
            End If
        Loop While changed

        Return cleaned
    End Function

    ''' <summary>
    ''' Normalizes a relative checksum file path by removing quotes, backticks, binary '*' prefixes,
    ''' and leading './' or '.\' segments, converting separators to '/'.
    ''' </summary>
    Public Function NormalizeChecksumPath(rawName As String) As String
        Dim cleaned = StripFormattingWrappers(rawName)
        If String.IsNullOrEmpty(cleaned) Then Return String.Empty

        ' Strip leading '*' binary-mode markers and re-unwrap quotes in case of *"./file.zip".
        Do While cleaned.StartsWith("*"c)
            cleaned = StripFormattingWrappers(cleaned.Substring(1))
        Loop

        cleaned = cleaned.Replace("\"c, "/"c)
        Do While cleaned.StartsWith("./", StringComparison.Ordinal)
            cleaned = cleaned.Substring(2)
        Loop

        Return cleaned.Trim()
    End Function

    ''' <summary>
    ''' Extracts the normalized file basename from a checksum entry or target filename.
    ''' </summary>
    Public Function NormalizeChecksumFilename(rawName As String) As String
        Dim normalizedPath = NormalizeChecksumPath(rawName)
        If String.IsNullOrEmpty(normalizedPath) Then Return String.Empty

        Dim lastSlash = normalizedPath.LastIndexOf("/"c)
        If lastSlash >= 0 Then
            Return normalizedPath.Substring(lastSlash + 1).Trim()
        End If
        Return normalizedPath
    End Function

    Private Function LooksLikeFilenameToken(rawLabel As String, normalizedPath As String) As Boolean
        If String.IsNullOrWhiteSpace(normalizedPath) Then Return False
        If NonChecksumLabelNames.Contains(normalizedPath) OrElse ChecksumLabelNames.Contains(normalizedPath) Then
            Return False
        End If
        If normalizedPath.Contains("://", StringComparison.OrdinalIgnoreCase) Then Return False

        ' Require an extension or path separator, or explicit quoting, so prose phrases are not treated as filenames.
        Dim wasQuoted = rawLabel.Trim().StartsWith(""""c) OrElse rawLabel.Trim().StartsWith("'"c) OrElse rawLabel.Trim().StartsWith("`"c)
        Return normalizedPath.Contains("."c) OrElse normalizedPath.Contains("/"c) OrElse wasQuoted
    End Function

    ''' <summary>
    ''' Extracts a SHA-256 hash (64 lowercase hex characters) from checksum files or release notes.
    ''' Supports 'hash filename', 'hash *filename', 'filename: hash', and 'SHA256 (filename) = hash',
    ''' stripping './' and '*' prefixes.
    ''' Rejects permissive 64-hex fallbacks: returns an empty string unless the hash is explicitly paired
    ''' with the target filename or the text contains a single unambiguous checksum hash.
    ''' </summary>
    Public Function ExtractSha256FromText(text As String, Optional filename As String = Nothing) As String
        If String.IsNullOrWhiteSpace(text) Then Return String.Empty

        Dim targetPath = NormalizeChecksumPath(filename)
        Dim targetBase = NormalizeChecksumFilename(filename)

        Dim pairedEntries As New List(Of (NormalizedPath As String, BaseName As String, Hash As String))()
        Dim labeledChecksumHashes As New List(Of String)()

        Dim normalizedText = text.TrimStart(ChrW(&HFEFF))
        Dim lines = normalizedText.Split({vbCrLf, vbLf, vbCr}, StringSplitOptions.RemoveEmptyEntries)

        For Each rawLine In lines
            Dim line = rawLine.Trim().TrimStart(ChrW(&HFEFF))
            If String.IsNullOrWhiteSpace(line) OrElse line.StartsWith("#"c) Then Continue For

            ' Strip markdown blockquote and bullet prefixes only when followed by whitespace so '*file' is untouched.
            Do While line.StartsWith(">"c)
                line = line.Substring(1).TrimStart()
            Loop
            If line.StartsWith("- ") OrElse line.StartsWith("* ") Then
                line = line.Substring(2).TrimStart()
            End If

            ' Unwrap a line enclosed wholly in backticks (e.g. "`hash  file`").
            If line.Length >= 2 AndAlso line.StartsWith("`"c) AndAlso line.EndsWith("`"c) Then
                Dim inner = line.Substring(1, line.Length - 2).Trim()
                If Not inner.Contains("`"c) Then
                    line = inner
                End If
            End If

            ' 1. BSD / OpenSSL format: "SHA256 (file) = hash"
            Dim bsdMatch = BsdChecksumRegex.Match(line)
            If bsdMatch.Success Then
                Dim filePath = NormalizeChecksumPath(bsdMatch.Groups("file").Value)
                Dim fileBase = NormalizeChecksumFilename(bsdMatch.Groups("file").Value)
                Dim hashVal = bsdMatch.Groups("hash").Value.ToLowerInvariant()
                If Not String.IsNullOrEmpty(fileBase) Then
                    pairedEntries.Add((filePath, fileBase, hashVal))
                End If
                Continue For
            End If

            ' 2. Standard sha256sum format: "hash  *./file" or "hash file"
            Dim stdMatch = StandardChecksumRegex.Match(line)
            If stdMatch.Success Then
                Dim rawFile = stdMatch.Groups("file").Value.Trim()
                Dim filePath = NormalizeChecksumPath(rawFile)
                Dim fileBase = NormalizeChecksumFilename(rawFile)
                Dim hashVal = stdMatch.Groups("hash").Value.ToLowerInvariant()
                If Not String.IsNullOrEmpty(fileBase) AndAlso Not filePath.Contains("://", StringComparison.OrdinalIgnoreCase) Then
                    pairedEntries.Add((filePath, fileBase, hashVal))
                End If
                Continue For
            End If

            ' 3. Reversed / labeled format: "file: hash", "./file: hash", "SHA-256: hash"
            Dim revMatch = ReversedChecksumRegex.Match(line)
            If revMatch.Success Then
                Dim rawLabel = revMatch.Groups("label").Value
                Dim cleanedLabel = NormalizeChecksumPath(rawLabel)
                Dim hashVal = revMatch.Groups("hash").Value.ToLowerInvariant()

                If ChecksumLabelNames.Contains(cleanedLabel) Then
                    labeledChecksumHashes.Add(hashVal)
                ElseIf NonChecksumLabelNames.Contains(cleanedLabel) OrElse line.Contains("://", StringComparison.OrdinalIgnoreCase) Then
                    ' Explicitly non-checksum metadata (e.g. Commit:, Revision:, URL) -> ignore.
                ElseIf LooksLikeFilenameToken(rawLabel, cleanedLabel) Then
                    Dim fileBase = NormalizeChecksumFilename(rawLabel)
                    If Not String.IsNullOrEmpty(fileBase) Then
                        pairedEntries.Add((cleanedLabel, fileBase, hashVal))
                    End If
                End If
                Continue For
            End If

            ' 4. Markdown table row: "| file | hash |" or "| hash | file |"
            If line.StartsWith("|"c) AndAlso line.EndsWith("|"c) Then
                Dim cells = line.Split("|"c).
                    Select(Function(c) StripFormattingWrappers(c)).
                    Where(Function(c) Not String.IsNullOrWhiteSpace(c)).
                    ToList()
                If cells.Count >= 2 Then
                    Dim tableHash As String = Nothing
                    Dim tableFile As String = Nothing
                    For Each cell In cells
                        If tableHash Is Nothing AndAlso Whole64HexRegex.IsMatch(cell) Then
                            tableHash = cell.ToLowerInvariant()
                        ElseIf tableFile Is Nothing Then
                            Dim candidatePath = NormalizeChecksumPath(cell)
                            If LooksLikeFilenameToken(cell, candidatePath) Then
                                tableFile = cell
                            End If
                        End If
                    Next
                    If tableHash IsNot Nothing AndAlso tableFile IsNot Nothing Then
                        pairedEntries.Add((NormalizeChecksumPath(tableFile), NormalizeChecksumFilename(tableFile), tableHash))
                    End If
                End If
            End If
        Next

        ' Resolution Step 1: Explicit target filename pairing
        If Not String.IsNullOrEmpty(targetBase) Then
            ' Prefer exact relative path match when targetPath contains a directory separator.
            Dim exactPathMatches As List(Of String) = Nothing
            If targetPath.Contains("/"c) Then
                exactPathMatches = pairedEntries.
                    Where(Function(e) String.Equals(e.NormalizedPath, targetPath, StringComparison.OrdinalIgnoreCase)).
                    Select(Function(e) e.Hash).
                    Distinct(StringComparer.OrdinalIgnoreCase).
                    ToList()
                If exactPathMatches.Count = 1 Then
                    Return exactPathMatches(0).ToLowerInvariant()
                ElseIf exactPathMatches.Count > 1 Then
                    ' Conflicting hashes for the same exact file -> Fail-Closed.
                    Return String.Empty
                End If
            End If

            Dim baseMatches = pairedEntries.
                Where(Function(e) String.Equals(e.BaseName, targetBase, StringComparison.OrdinalIgnoreCase)).
                Select(Function(e) e.Hash).
                Distinct(StringComparer.OrdinalIgnoreCase).
                ToList()

            If baseMatches.Count = 1 Then
                Return baseMatches(0).ToLowerInvariant()
            ElseIf baseMatches.Count > 1 Then
                ' Conflicting hashes for the same filename -> Fail-Closed.
                Return String.Empty
            End If

            ' If explicit filename pairings exist in the text and none matched the target filename, fail closed.
            If pairedEntries.Count > 0 Then
                Return String.Empty
            End If
        ElseIf pairedEntries.Count = 1 Then
            ' Caller omitted target filename and there is exactly one paired entry.
            Return pairedEntries(0).Hash.ToLowerInvariant()
        ElseIf pairedEntries.Count > 1 Then
            Return String.Empty
        End If

        ' Resolution Step 2: Single unambiguous hash (no conflicting hashes or other-file pairings)
        Dim allDistinctHashes As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        For Each m As Match In Exact64HexRegex.Matches(normalizedText)
            allDistinctHashes.Add(m.Value.ToLowerInvariant())
        Next

        If allDistinctHashes.Count <> 1 Then
            Return String.Empty
        End If

        Dim singleHash = allDistinctHashes.First()

        ' 2a. Raw standalone single-hash file (e.g. "<64-hex>\n")
        Dim wholeUnwrapped = StripFormattingWrappers(normalizedText)
        If Whole64HexRegex.IsMatch(wholeUnwrapped) Then
            Return wholeUnwrapped.ToLowerInvariant()
        End If

        ' 2b. Single explicitly labeled checksum line (e.g. "SHA-256: <64-hex>" or "Checksum: <64-hex>")
        If labeledChecksumHashes.Count = 1 AndAlso
           String.Equals(labeledChecksumHashes(0), singleHash, StringComparison.OrdinalIgnoreCase) Then
            Return singleHash.ToLowerInvariant()
        End If

        ' Do not accept unlabeled 64-hex tokens embedded in prose, URLs, or commit metadata.
        Return String.Empty
    End Function

    ''' <summary>
    ''' Selects the primary update ZIP asset and orders checksum assets by specificity for that ZIP.
    ''' </summary>
    Public Function SelectReleaseAssets(assets As IEnumerable(Of (Name As String, Url As String))) As ReleaseAssetSelection
        Dim result As New ReleaseAssetSelection()
        If assets Is Nothing Then Return result

        Dim zipAssets As New List(Of (Name As String, Url As String))()
        Dim checksumAssets As New List(Of (Name As String, Url As String))()

        For Each asset In assets
            Dim name = If(asset.Name, String.Empty).Trim()
            Dim url = If(asset.Url, String.Empty).Trim()
            If String.IsNullOrEmpty(name) OrElse String.IsNullOrEmpty(url) Then Continue For

            If name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) Then
                zipAssets.Add((name, url))
            ElseIf IsChecksumAssetName(name) Then
                checksumAssets.Add((name, url))
            End If
        Next

        If zipAssets.Count = 0 Then Return result

        ' Prefer the primary HidaChat portable archive over secondary ZIP assets if multiple exist.
        Dim selectedZip = zipAssets.FirstOrDefault(Function(z) z.Name.StartsWith("HidaChat", StringComparison.OrdinalIgnoreCase))
        If String.IsNullOrEmpty(selectedZip.Name) Then
            selectedZip = zipAssets(0)
        End If

        result.ZipFileName = selectedZip.Name
        result.ZipUrl = selectedZip.Url

        Dim expectedShaName = selectedZip.Name & ".sha256"
        Dim expectedShaSumName = selectedZip.Name & ".sha256sum"

        ' Order checksum assets:
        ' 1. Exact "<zipName>.sha256" / "<zipName>.sha256sum"
        ' 2. Multi-file checksum manifests (SHA256SUMS, checksums.txt, etc.)
        ' 3. Other generic .sha256 / .sha256sum files not explicitly tied to a different .zip asset
        Dim scored = checksumAssets.
            Select(Function(c, idx)
                       Dim priority As Integer
                       If c.Name.Equals(expectedShaName, StringComparison.OrdinalIgnoreCase) OrElse
                          c.Name.Equals(expectedShaSumName, StringComparison.OrdinalIgnoreCase) Then
                           priority = 0
                       ElseIf IsManifestChecksumAssetName(c.Name) Then
                           priority = 1
                       ElseIf c.Name.EndsWith(".zip.sha256", StringComparison.OrdinalIgnoreCase) OrElse
                              c.Name.EndsWith(".zip.sha256sum", StringComparison.OrdinalIgnoreCase) Then
                           ' Explicitly belongs to a different ZIP archive -> deprioritize/exclude.
                           priority = 99
                       Else
                           priority = 2
                       End If
                       Return New With {.Url = c.Url, .Priority = priority, .Index = idx}
                   End Function).
            Where(Function(x) x.Priority < 99).
            OrderBy(Function(x) x.Priority).
            ThenBy(Function(x) x.Index).
            Select(Function(x) x.Url).
            Distinct(StringComparer.OrdinalIgnoreCase).
            ToList()

        result.ChecksumAssetUrls.AddRange(scored)
        Return result
    End Function

    Private Function IsChecksumAssetName(name As String) As Boolean
        If String.IsNullOrWhiteSpace(name) Then Return False
        Return name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) OrElse
               name.EndsWith(".sha256sum", StringComparison.OrdinalIgnoreCase) OrElse
               IsManifestChecksumAssetName(name)
    End Function

    Private Function IsManifestChecksumAssetName(name As String) As Boolean
        If String.IsNullOrWhiteSpace(name) Then Return False
        Return name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase) OrElse
               name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) OrElse
               name.Equals("SHA256SUMS.sha256", StringComparison.OrdinalIgnoreCase) OrElse
               name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase) OrElse
               name.Equals("checksums.sha256", StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Resolves the expected SHA-256 checksum for a release using attached checksum assets first
    ''' and falling back to release notes only if no checksum asset yielded a valid hash.
    ''' Returns an empty string when no verifiable hash exists (Fail-Closed).
    ''' </summary>
    Public Async Function ResolveExpectedSha256Async(
        checksumAssetUrls As IEnumerable(Of String),
        releaseNotes As String,
        zipFileName As String,
        fetchTextAsync As Func(Of String, Task(Of String)),
        Optional logAction As Action(Of String) = Nothing
    ) As Task(Of String)
        If checksumAssetUrls IsNot Nothing AndAlso fetchTextAsync IsNot Nothing Then
            For Each assetUrl In checksumAssetUrls
                If String.IsNullOrWhiteSpace(assetUrl) Then Continue For
                Try
                    logAction?.Invoke($"Downloading SHA-256 checksum file from: {assetUrl}")
                    Dim checksumContent = Await fetchTextAsync(assetUrl)
                    Dim extracted = ExtractSha256FromText(checksumContent, zipFileName)
                    If Not String.IsNullOrEmpty(extracted) Then
                        Return extracted
                    End If
                Catch ex As Exception
                    logAction?.Invoke($"Could not download or parse checksum asset: {ex.Message}")
                End Try
            Next
        End If

        Return ExtractSha256FromText(releaseNotes, zipFileName)
    End Function

    ''' <summary>
    ''' Computes lowercase hexadecimal SHA-256 digest directly from a stream.
    ''' </summary>
    Public Async Function ComputeSha256Async(stream As Stream) As Task(Of String)
        If stream Is Nothing Then Return String.Empty
        Dim hashBytes = Await SHA256.HashDataAsync(stream)
        Return Convert.ToHexString(hashBytes).ToLowerInvariant()
    End Function

    ''' <summary>
    ''' Computes lowercase hexadecimal SHA-256 digest for a byte array.
    ''' </summary>
    Public Function ComputeSha256(data As Byte()) As String
        If data Is Nothing OrElse data.Length = 0 Then Return String.Empty
        Dim hashBytes = SHA256.HashData(data)
        Return Convert.ToHexString(hashBytes).ToLowerInvariant()
    End Function

    ''' <summary>
    ''' Evaluates Fail-Closed integrity verification from expected and computed SHA-256 digests.
    ''' </summary>
    Public Function VerifySha256Digest(expectedHash As String, computedHash As String) As IntegrityVerificationResult
        Dim cleanExpected = StripFormattingWrappers(expectedHash).ToLowerInvariant()
        Dim cleanComputed = StripFormattingWrappers(computedHash).ToLowerInvariant()

        If String.IsNullOrEmpty(cleanExpected) OrElse Not Whole64HexRegex.IsMatch(cleanExpected) Then
            Return New IntegrityVerificationResult With {
                .Status = IntegrityCheckStatus.MissingChecksum,
                .ExpectedHash = String.Empty,
                .ComputedHash = cleanComputed
            }
        End If

        If String.IsNullOrEmpty(cleanComputed) OrElse Not Whole64HexRegex.IsMatch(cleanComputed) OrElse
           Not String.Equals(cleanComputed, cleanExpected, StringComparison.OrdinalIgnoreCase) Then
            Return New IntegrityVerificationResult With {
                .Status = IntegrityCheckStatus.ChecksumMismatch,
                .ExpectedHash = cleanExpected,
                .ComputedHash = cleanComputed
            }
        End If

        Return New IntegrityVerificationResult With {
            .Status = IntegrityCheckStatus.Verified,
            .ExpectedHash = cleanExpected,
            .ComputedHash = cleanComputed
        }
    End Function

    ''' <summary>
    ''' Computes the SHA-256 hash of a file on disk and enforces Fail-Closed verification against expectedHash.
    ''' </summary>
    Public Async Function VerifyFileSha256Async(filePath As String, expectedHash As String) As Task(Of IntegrityVerificationResult)
        Dim cleanExpected = StripFormattingWrappers(expectedHash).ToLowerInvariant()
        If String.IsNullOrEmpty(cleanExpected) OrElse Not Whole64HexRegex.IsMatch(cleanExpected) Then
            Return New IntegrityVerificationResult With {
                .Status = IntegrityCheckStatus.MissingChecksum,
                .ExpectedHash = String.Empty,
                .ComputedHash = String.Empty
            }
        End If

        If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
            Return New IntegrityVerificationResult With {
                .Status = IntegrityCheckStatus.ChecksumMismatch,
                .ExpectedHash = cleanExpected,
                .ComputedHash = String.Empty
            }
        End If

        Dim computedSha256 As String
        Using fs = File.OpenRead(filePath)
            computedSha256 = Await ComputeSha256Async(fs)
        End Using

        Return VerifySha256Digest(cleanExpected, computedSha256)
    End Function

End Module
