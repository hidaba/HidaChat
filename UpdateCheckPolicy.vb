Option Explicit On
Option Strict On

Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Globalization
Imports System.IO
Imports System.Net
Imports System.Net.Http
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading

''' <summary>
''' Parsed GitHub release metadata relevant to OTA update evaluation and asset selection.
''' </summary>
Public NotInheritable Class UpdateReleaseInfo
    Public Property Version As String = String.Empty
    Public Property DownloadUrl As String = String.Empty
    Public Property ZipFileName As String = String.Empty
    Public Property Sha256Url As String = String.Empty
    Public Property ChecksumAssetUrls As New List(Of String)()
    Public Property ExpectedSha256 As String = String.Empty
    Public Property Notes As String = String.Empty
    Public Property IsDraft As Boolean = False
    Public Property IsPrerelease As Boolean = False
End Class

''' <summary>
''' Low-level outcome of querying the GitHub Releases API endpoint.
''' </summary>
Public Enum ReleaseFetchStatus
    Success = 0
    NoZipAsset = 1
    NetworkError = 2
    Timeout = 3
    RateLimited = 4
    NotFound = 5
    HttpError = 6
    ParseError = 7
End Enum

''' <summary>
''' Structured result returned by <see cref="UpdateCheckPolicy.FetchReleaseAsync"/>.
''' </summary>
Public NotInheritable Class ReleaseFetchResult
    Public Property Status As ReleaseFetchStatus
    Public Property Release As UpdateReleaseInfo
    Public Property HttpStatusCode As Integer
    Public Property HttpReasonPhrase As String = String.Empty
    Public Property RateLimitResetLocalTime As String = String.Empty
    Public Property ErrorDetail As String = String.Empty
End Class

''' <summary>
''' High-level outcome of an update check invocation.
''' </summary>
Public Enum UpdateCheckOutcome
    SkippedAlreadyChecked = 0
    SkippedDisabled = 1
    SkippedBusy = 2
    UpToDate = 3
    RemoteOlderOrEqual = 4
    UpdateAvailable = 5
    NoZipAsset = 6
    NetworkError = 7
    Timeout = 8
    RateLimited = 9
    NotFound = 10
    HttpError = 11
    ParseError = 12
End Enum

''' <summary>
''' Severity level for user-facing update check dialogs.
''' </summary>
Public Enum UpdateDialogSeverity
    None = 0
    Information = 1
    Warning = 2
    ErrorAlert = 3
    Question = 4
End Enum

''' <summary>
''' Complete decision produced by <see cref="UpdateCheckPolicy.ExecuteUpdateCheckAsync"/>,
''' including localized dialog content when user feedback is required.
''' </summary>
Public NotInheritable Class UpdateCheckDecision
    Public Property Outcome As UpdateCheckOutcome
    Public Property Release As UpdateReleaseInfo
    Public Property HttpStatusCode As Integer
    Public Property HttpReasonPhrase As String = String.Empty
    Public Property RateLimitResetLocalTime As String = String.Empty
    Public Property ErrorDetail As String = String.Empty
    Public Property ShouldNotifyUser As Boolean
    Public Property DialogTitle As String = String.Empty
    Public Property DialogMessage As String = String.Empty
    Public Property DialogSeverity As UpdateDialogSeverity = UpdateDialogSeverity.None
    Public Property CheckSucceeded As Boolean
    Public Property ShouldScheduleStartupRetry As Boolean
End Class

''' <summary>
''' Thread-safe coordination state tracking whether a startup check has succeeded
''' and guarding against concurrent update checks or installations.
''' </summary>
Public NotInheritable Class UpdateCheckState
    Private _hasChecked As Integer = 0
    Private _isCheckingOrUpdating As Integer = 0

    Public ReadOnly Property HasChecked As Boolean
        Get
            Return Volatile.Read(_hasChecked) = 1
        End Get
    End Property

    Public ReadOnly Property IsCheckingOrUpdating As Boolean
        Get
            Return Volatile.Read(_isCheckingOrUpdating) = 1
        End Get
    End Property

    Public Function TryEnterCheck() As Boolean
        Return Interlocked.CompareExchange(_isCheckingOrUpdating, 1, 0) = 0
    End Function

    Public Sub ExitCheck()
        Interlocked.Exchange(_isCheckingOrUpdating, 0)
    End Sub

    Public Sub MarkChecked()
        Interlocked.Exchange(_hasChecked, 1)
    End Sub

    Public Sub ResetChecked()
        Interlocked.Exchange(_hasChecked, 0)
    End Sub
End Class

''' <summary>
''' Parsed semantic version components (numeric core parts, optional pre-release, and optional build metadata).
''' </summary>
Public Structure ParsedSemVer
    Public BaseParts As Integer()
    Public Prerelease As String
    Public BuildMetadata As String
End Structure

''' <summary>
''' Outcome of attempting to start the compiled updater executable or its fallback batch script (TASK-0122).
''' </summary>
Public Enum UpdaterLaunchOutcome
    PrimaryLaunched = 0
    FallbackBatchLaunched = 1
    Failed = 2
End Enum

''' <summary>
''' Result of attempting updater handoff after <c>ForceExitForUpdateAsync</c>, including
''' localized dialog payloads when both primary and fallback launches fail (TASK-0122).
''' </summary>
Public NotInheritable Class UpdaterLaunchResult
    Public Property Outcome As UpdaterLaunchOutcome = UpdaterLaunchOutcome.Failed
    Public ReadOnly Property Succeeded As Boolean
        Get
            Return Outcome <> UpdaterLaunchOutcome.Failed
        End Get
    End Property
    Public Property PrimaryError As String = String.Empty
    Public Property FallbackError As String = String.Empty
    Public Property CombinedErrorDetail As String = String.Empty
    Public Property FallbackBatchPath As String = String.Empty
    Public Property DialogTitle As String = String.Empty
    Public Property DialogMessage As String = String.Empty
    Public Property RestartFailedTitle As String = String.Empty
    Public Property RestartFailedMessage As String = String.Empty
    Public Property RestartAttempted As Boolean = False
    Public Property RestartSucceeded As Boolean = False
End Class

''' <summary>
''' Centralizes SemVer 2.0 comparison, GitHub Releases API parsing, HTTP/network error classification,
''' localized feedback formatting, and startup latch state management (TASK-0094, TASK-0095).
''' </summary>
Public Module UpdateCheckPolicy

    ''' <summary>
    ''' Strips leading 'v' prefix and whitespace from a version string (e.g. "v1.6.5-beta" -> "1.6.5-beta").
    ''' </summary>
    Public Function CleanVersionString(verStr As String) As String
        If String.IsNullOrWhiteSpace(verStr) Then Return String.Empty
        Dim clean = verStr.Trim()
        If clean.StartsWith("v", StringComparison.OrdinalIgnoreCase) Then
            clean = clean.Substring(1)
        End If
        Return clean
    End Function

    Private Function StripBuildMetadata(verOrPre As String) As String
        If String.IsNullOrEmpty(verOrPre) Then Return String.Empty
        Dim plusIdx = verOrPre.IndexOf("+"c)
        If plusIdx >= 0 Then
            Return verOrPre.Substring(0, plusIdx).Trim()
        End If
        Return verOrPre.Trim()
    End Function

    Private Function IsAllDigits(value As String) As Boolean
        If String.IsNullOrEmpty(value) Then Return False
        For Each ch As Char In value
            If ch < "0"c OrElse ch > "9"c Then Return False
        Next
        Return True
    End Function

    Private Function CompareNumericSegments(numA As String, numB As String) As Integer
        Dim valA As Integer
        Dim valB As Integer
        If Integer.TryParse(numA, NumberStyles.None, CultureInfo.InvariantCulture, valA) AndAlso
           Integer.TryParse(numB, NumberStyles.None, CultureInfo.InvariantCulture, valB) Then
            Return valA.CompareTo(valB)
        End If

        Dim normA = numA.TrimStart("0"c)
        Dim normB = numB.TrimStart("0"c)
        If normA.Length = 0 Then normA = "0"
        If normB.Length = 0 Then normB = "0"

        If normA.Length <> normB.Length Then
            Return normA.Length.CompareTo(normB.Length)
        End If
        Return String.CompareOrdinal(normA, normB)
    End Function

    ''' <summary>
    ''' Parses a SemVer-compatible version string into numeric core parts, pre-release suffix, and build metadata.
    ''' </summary>
    Public Function TryParseSemVer(verStr As String, ByRef parsed As ParsedSemVer) As Boolean
        parsed = Nothing
        Dim clean = CleanVersionString(verStr)
        If String.IsNullOrEmpty(clean) Then Return False

        Dim plusIdx = clean.IndexOf("+"c)
        Dim coreAndPre = If(plusIdx >= 0, clean.Substring(0, plusIdx).Trim(), clean)
        Dim buildMeta = If(plusIdx >= 0, clean.Substring(plusIdx + 1).Trim(), String.Empty)

        Dim dashIdx = coreAndPre.IndexOf("-"c)
        Dim baseStr = If(dashIdx >= 0, coreAndPre.Substring(0, dashIdx).Trim(), coreAndPre)
        Dim preStr = If(dashIdx >= 0, coreAndPre.Substring(dashIdx + 1).Trim(), String.Empty)

        If String.IsNullOrEmpty(baseStr) Then Return False
        If dashIdx >= 0 AndAlso String.IsNullOrEmpty(preStr) Then Return False

        Dim rawParts = baseStr.Split("."c)
        Dim baseParts(rawParts.Length - 1) As Integer
        For i As Integer = 0 To rawParts.Length - 1
            Dim part = rawParts(i).Trim()
            If String.IsNullOrEmpty(part) Then Return False
            Dim parsedPart As Integer
            If Not Integer.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, parsedPart) Then
                Return False
            End If
            baseParts(i) = parsedPart
        Next

        parsed = New ParsedSemVer With {
            .BaseParts = baseParts,
            .Prerelease = preStr,
            .BuildMetadata = buildMeta
        }
        Return True
    End Function

    ''' <summary>
    ''' Compares two SemVer 2.0 pre-release suffixes (e.g. "beta2" vs "beta10", "beta.2" vs "beta.10", "2" vs "1a").
    ''' Dot-separated identifiers follow SemVer 2.0 precedence rules, while alphanumeric identifiers compare
    ''' embedded digit segments numerically so "beta10" orders after "beta9".
    ''' </summary>
    Public Function ComparePrerelease(preA As String, preB As String) As Integer
        Dim cleanA = StripBuildMetadata(preA)
        Dim cleanB = StripBuildMetadata(preB)

        If String.Equals(cleanA, cleanB, StringComparison.OrdinalIgnoreCase) Then Return 0
        If String.IsNullOrEmpty(cleanA) AndAlso Not String.IsNullOrEmpty(cleanB) Then Return 1
        If Not String.IsNullOrEmpty(cleanA) AndAlso String.IsNullOrEmpty(cleanB) Then Return -1

        Dim idsA = cleanA.Split("."c)
        Dim idsB = cleanB.Split("."c)
        Dim idCount = Math.Min(idsA.Length, idsB.Length)

        For i As Integer = 0 To idCount - 1
            Dim idA = idsA(i)
            Dim idB = idsB(i)

            If String.Equals(idA, idB, StringComparison.OrdinalIgnoreCase) Then Continue For

            Dim isNumA = IsAllDigits(idA)
            Dim isNumB = IsAllDigits(idB)

            If isNumA AndAlso isNumB Then
                Dim numCmp = CompareNumericSegments(idA, idB)
                If numCmp <> 0 Then Return numCmp
            ElseIf isNumA AndAlso Not isNumB Then
                ' Per SemVer 2.0 §11.4.3, numeric identifiers always have lower precedence than non-numeric identifiers.
                Return -1
            ElseIf Not isNumA AndAlso isNumB Then
                Return 1
            Else
                Dim toksA = Regex.Matches(idA, "\d+|[^\d]+")
                Dim toksB = Regex.Matches(idB, "\d+|[^\d]+")
                Dim tokCount = Math.Min(toksA.Count, toksB.Count)

                For j As Integer = 0 To tokCount - 1
                    Dim tokA = toksA(j).Value
                    Dim tokB = toksB(j).Value

                    Dim tokNumA = IsAllDigits(tokA)
                    Dim tokNumB = IsAllDigits(tokB)

                    If tokNumA AndAlso tokNumB Then
                        Dim segCmp = CompareNumericSegments(tokA, tokB)
                        If segCmp <> 0 Then Return segCmp
                    ElseIf tokNumA AndAlso Not tokNumB Then
                        Return -1
                    ElseIf Not tokNumA AndAlso tokNumB Then
                        Return 1
                    Else
                        Dim alphaCmp = String.Compare(tokA, tokB, StringComparison.OrdinalIgnoreCase)
                        If alphaCmp <> 0 Then Return alphaCmp
                    End If
                Next

                If toksA.Count <> toksB.Count Then
                    Return toksA.Count.CompareTo(toksB.Count)
                End If
            End If
        Next

        ' Per SemVer 2.0 §11.4.4, a larger set of pre-release fields has higher precedence if all preceding match.
        Return idsA.Length.CompareTo(idsB.Length)
    End Function

    ''' <summary>
    ''' Compares two SemVer version strings ignoring build metadata (+...).
    ''' Returns True if both versions parse cleanly; comparison is &lt; 0, 0, or &gt; 0.
    ''' </summary>
    Public Function TryCompareVersions(versionA As String, versionB As String, ByRef comparison As Integer) As Boolean
        comparison = 0
        Dim parsedA As ParsedSemVer = Nothing
        Dim parsedB As ParsedSemVer = Nothing
        If Not TryParseSemVer(versionA, parsedA) OrElse Not TryParseSemVer(versionB, parsedB) Then
            Return False
        End If

        Dim maxLen = Math.Max(parsedA.BaseParts.Length, parsedB.BaseParts.Length)
        For i As Integer = 0 To maxLen - 1
            Dim aVal = If(i < parsedA.BaseParts.Length, parsedA.BaseParts(i), 0)
            Dim bVal = If(i < parsedB.BaseParts.Length, parsedB.BaseParts(i), 0)
            If aVal <> bVal Then
                comparison = aVal.CompareTo(bVal)
                Return True
            End If
        Next

        Dim hasPreA = Not String.IsNullOrEmpty(parsedA.Prerelease)
        Dim hasPreB = Not String.IsNullOrEmpty(parsedB.Prerelease)

        If Not hasPreA AndAlso hasPreB Then
            comparison = 1
        ElseIf hasPreA AndAlso Not hasPreB Then
            comparison = -1
        ElseIf hasPreA AndAlso hasPreB Then
            comparison = ComparePrerelease(parsedA.Prerelease, parsedB.Prerelease)
        Else
            comparison = 0
        End If

        Return True
    End Function

    ''' <summary>
    ''' Returns True if the remote version is strictly newer than the current version according to SemVer 2.0 rules.
    ''' </summary>
    Public Function IsNewerVersion(remote As String, current As String) As Boolean
        Dim cmp As Integer = 0
        If Not TryCompareVersions(remote, current, cmp) Then
            Return False
        End If
        Return cmp > 0
    End Function

    ''' <summary>
    ''' Parses release metadata and selected assets from a GitHub Releases JSON element.
    ''' </summary>
    Public Function ParseRelease(rel As JsonElement, Optional logAction As Action(Of String) = Nothing) As UpdateReleaseInfo
        Try
            Dim prop As JsonElement = Nothing
            Dim tagName As String = String.Empty
            If rel.TryGetProperty("tag_name", prop) AndAlso prop.ValueKind = JsonValueKind.String Then
                tagName = If(prop.GetString(), String.Empty)
            End If
            Dim cleanVer = CleanVersionString(tagName)

            Dim notes As String = String.Empty
            If rel.TryGetProperty("body", prop) AndAlso prop.ValueKind = JsonValueKind.String Then
                notes = If(prop.GetString(), String.Empty)
            End If

            Dim isDraft As Boolean = False
            If rel.TryGetProperty("draft", prop) AndAlso (prop.ValueKind = JsonValueKind.True OrElse prop.ValueKind = JsonValueKind.False) Then
                isDraft = prop.GetBoolean()
            End If

            Dim isPrerelease As Boolean = False
            If rel.TryGetProperty("prerelease", prop) AndAlso (prop.ValueKind = JsonValueKind.True OrElse prop.ValueKind = JsonValueKind.False) Then
                isPrerelease = prop.GetBoolean()
            End If

            Dim assets As New List(Of (Name As String, Url As String))()
            If rel.TryGetProperty("assets", prop) AndAlso prop.ValueKind = JsonValueKind.Array Then
                For Each asset In prop.EnumerateArray()
                    Dim assetProp As JsonElement = Nothing
                    Dim name As String = String.Empty
                    Dim assetUrl As String = String.Empty

                    If asset.TryGetProperty("name", assetProp) AndAlso assetProp.ValueKind = JsonValueKind.String Then
                        name = If(assetProp.GetString(), String.Empty)
                    End If

                    If asset.TryGetProperty("browser_download_url", assetProp) AndAlso assetProp.ValueKind = JsonValueKind.String Then
                        assetUrl = If(assetProp.GetString(), String.Empty)
                    End If

                    assets.Add((name, assetUrl))
                Next
            End If

            Dim selectedAssets = UpdateIntegrityPolicy.SelectReleaseAssets(assets)
            Dim zipUrl = selectedAssets.ZipUrl
            Dim zipName = selectedAssets.ZipFileName
            Dim sha256Url = If(selectedAssets.ChecksumAssetUrls.Count > 0, selectedAssets.ChecksumAssetUrls(0), String.Empty)
            Dim expectedHash = UpdateIntegrityPolicy.ExtractSha256FromText(notes, zipName)

            Return New UpdateReleaseInfo With {
                .Version = cleanVer,
                .DownloadUrl = zipUrl,
                .ZipFileName = zipName,
                .Sha256Url = sha256Url,
                .ChecksumAssetUrls = selectedAssets.ChecksumAssetUrls,
                .ExpectedSha256 = expectedHash,
                .Notes = notes,
                .IsDraft = isDraft,
                .IsPrerelease = isPrerelease
            }
        Catch ex As Exception
            logAction?.Invoke($"Error parsing release JSON: {ex.Message}")
            Return Nothing
        End Try
    End Function

    ''' <summary>
    ''' Queries GitHub Releases API and classifies HTTP status codes, network/timeout exceptions,
    ''' and releases missing ZIP assets into a structured <see cref="ReleaseFetchResult"/>.
    ''' </summary>
    Public Async Function FetchReleaseAsync(
        httpClient As HttpClient,
        apiUrl As String,
        currentVersion As String,
        Optional cancellationToken As CancellationToken = Nothing,
        Optional logAction As Action(Of String) = Nothing
    ) As Task(Of ReleaseFetchResult)
        If httpClient Is Nothing Then Throw New ArgumentNullException(NameOf(httpClient))

        Try
            Using response = Await httpClient.GetAsync(apiUrl, cancellationToken).ConfigureAwait(False)
                If Not response.IsSuccessStatusCode Then
                    Dim statusCode = CInt(response.StatusCode)
                    Dim reason = If(response.ReasonPhrase, String.Empty)
                    logAction?.Invoke($"GitHub API response code: {response.StatusCode} ({reason})")

                    If response.StatusCode = HttpStatusCode.Forbidden OrElse statusCode = 429 Then
                        Dim resetLocalTime = TryExtractRateLimitResetTime(response)
                        Return New ReleaseFetchResult With {
                            .Status = ReleaseFetchStatus.RateLimited,
                            .HttpStatusCode = statusCode,
                            .HttpReasonPhrase = reason,
                            .RateLimitResetLocalTime = resetLocalTime
                        }
                    End If

                    If response.StatusCode = HttpStatusCode.NotFound Then
                        Return New ReleaseFetchResult With {
                            .Status = ReleaseFetchStatus.NotFound,
                            .HttpStatusCode = statusCode,
                            .HttpReasonPhrase = reason
                        }
                    End If

                    Return New ReleaseFetchResult With {
                        .Status = ReleaseFetchStatus.HttpError,
                        .HttpStatusCode = statusCode,
                        .HttpReasonPhrase = reason
                    }
                End If

                Dim jsonText = Await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(False)
                Using doc As JsonDocument = JsonDocument.Parse(jsonText)
                    Dim root = doc.RootElement

                    If root.ValueKind = JsonValueKind.Array Then
                        Dim newestWithZip As UpdateReleaseInfo = Nothing
                        Dim newestOverall As UpdateReleaseInfo = Nothing

                        For Each rel In root.EnumerateArray()
                            Dim info = ParseRelease(rel, logAction)
                            If info Is Nothing OrElse info.IsDraft Then Continue For

                            Dim parsedVer As ParsedSemVer = Nothing
                            If Not TryParseSemVer(info.Version, parsedVer) Then
                                logAction?.Invoke($"Skipping GitHub release with non-SemVer tag '{info.Version}'.")
                                Continue For
                            End If

                            If newestOverall Is Nothing OrElse IsNewerVersion(info.Version, newestOverall.Version) Then
                                newestOverall = info
                            End If

                            If Not String.IsNullOrEmpty(info.DownloadUrl) Then
                                If newestWithZip Is Nothing OrElse IsNewerVersion(info.Version, newestWithZip.Version) Then
                                    newestWithZip = info
                                End If
                            End If
                        Next

                        If newestWithZip IsNot Nothing Then
                            ' If a newer published release exists without a ZIP asset and no installable newer release exists,
                            ' report NoZipAsset instead of falsely reporting UpToDate.
                            If newestOverall IsNot Nothing AndAlso
                               String.IsNullOrEmpty(newestOverall.DownloadUrl) AndAlso
                               IsNewerVersion(newestOverall.Version, newestWithZip.Version) AndAlso
                               Not IsNewerVersion(newestWithZip.Version, currentVersion) Then
                                Return New ReleaseFetchResult With {
                                    .Status = ReleaseFetchStatus.NoZipAsset,
                                    .Release = newestOverall
                                }
                            End If

                            Return New ReleaseFetchResult With {
                                .Status = ReleaseFetchStatus.Success,
                                .Release = newestWithZip
                            }
                        End If

                        If newestOverall IsNot Nothing Then
                            Return New ReleaseFetchResult With {
                                .Status = ReleaseFetchStatus.NoZipAsset,
                                .Release = newestOverall
                            }
                        End If

                        Return New ReleaseFetchResult With {
                            .Status = ReleaseFetchStatus.NotFound,
                            .HttpStatusCode = 404,
                            .HttpReasonPhrase = "No releases found"
                        }
                    ElseIf root.ValueKind = JsonValueKind.Object Then
                        Dim info = ParseRelease(root, logAction)
                        If info Is Nothing Then
                            Return New ReleaseFetchResult With {
                                .Status = ReleaseFetchStatus.ParseError,
                                .ErrorDetail = "Unable to parse release object from GitHub API response."
                            }
                        End If

                        If info.IsDraft Then
                            Return New ReleaseFetchResult With {
                                .Status = ReleaseFetchStatus.NotFound,
                                .HttpStatusCode = 404,
                                .HttpReasonPhrase = "Latest release is a draft"
                            }
                        End If

                        If String.IsNullOrEmpty(info.DownloadUrl) Then
                            Return New ReleaseFetchResult With {
                                .Status = ReleaseFetchStatus.NoZipAsset,
                                .Release = info
                            }
                        End If

                        Return New ReleaseFetchResult With {
                            .Status = ReleaseFetchStatus.Success,
                            .Release = info
                        }
                    Else
                        Dim msg = $"Unexpected GitHub API response structure: {root.ValueKind}"
                        logAction?.Invoke(msg)
                        Return New ReleaseFetchResult With {
                            .Status = ReleaseFetchStatus.ParseError,
                            .ErrorDetail = msg
                        }
                    End If
                End Using
            End Using
        Catch ex As OperationCanceledException
            If cancellationToken.IsCancellationRequested Then
                Throw
            End If
            logAction?.Invoke($"GitHub update check timed out: {ex.Message}")
            Return New ReleaseFetchResult With {
                .Status = ReleaseFetchStatus.Timeout,
                .ErrorDetail = ex.Message
            }
        Catch ex As HttpRequestException
            logAction?.Invoke($"GitHub update check network error: {ex.Message}")
            Return New ReleaseFetchResult With {
                .Status = ReleaseFetchStatus.NetworkError,
                .ErrorDetail = ex.Message
            }
        Catch ex As JsonException
            logAction?.Invoke($"GitHub update check JSON parse error: {ex.Message}")
            Return New ReleaseFetchResult With {
                .Status = ReleaseFetchStatus.ParseError,
                .ErrorDetail = ex.Message
            }
        Catch ex As Exception
            logAction?.Invoke($"GitHub update check error: {ex.Message}")
            Return New ReleaseFetchResult With {
                .Status = ReleaseFetchStatus.NetworkError,
                .ErrorDetail = ex.Message
            }
        End Try
    End Function

    Private Function TryExtractRateLimitResetTime(response As HttpResponseMessage) As String
        If response Is Nothing OrElse response.Headers Is Nothing Then Return String.Empty
        Dim values As IEnumerable(Of String) = Nothing
        If response.Headers.TryGetValues("X-RateLimit-Reset", values) Then
            For Each raw In values
                Dim epochSeconds As Long
                If Long.TryParse(raw, epochSeconds) AndAlso epochSeconds > 0 Then
                    Try
                        Return DateTimeOffset.FromUnixTimeSeconds(epochSeconds).ToLocalTime().ToString("HH:mm")
                    Catch
                        Return String.Empty
                    End Try
                End If
            Next
        End If
        Return String.Empty
    End Function

    Private Function GetLocText(loc As AppLocalizations, key As String, fallback As String, Optional params As Dictionary(Of String, String) = Nothing) As String
        If loc IsNot Nothing Then
            Return loc.Get(key, params)
        End If
        Dim result = fallback
        If params IsNot Nothing Then
            For Each kvp In params
                result = result.Replace("{" & kvp.Key & "}", If(kvp.Value, String.Empty))
            Next
        End If
        Return result
    End Function

    ''' <summary>
    ''' Resolves a non-null <see cref="AppLocalizations"/> instance, falling back to the active
    ''' <see cref="TranslationCacheService"/> UI dictionary when caller settings are unavailable.
    ''' </summary>
    Public Function ResolveLocalizations(loc As AppLocalizations) As AppLocalizations
        If loc IsNot Nothing Then Return loc
        Return TranslationCacheService.Instance.GetActiveLocalizations()
    End Function

    Private Function CreateDialogDecision(
        loc As AppLocalizations,
        titleKey As String,
        fallbackTitle As String,
        messageKey As String,
        fallbackMessage As String,
        severity As UpdateDialogSeverity,
        Optional params As Dictionary(Of String, String) = Nothing
    ) As UpdateCheckDecision
        Return New UpdateCheckDecision With {
            .ShouldNotifyUser = True,
            .DialogTitle = GetLocText(loc, titleKey, fallbackTitle),
            .DialogMessage = GetLocText(loc, messageKey, fallbackMessage, params),
            .DialogSeverity = severity
        }
    End Function

    ''' <summary>
    ''' Returns a localized update stage label, falling back to <paramref name="englishFallback"/> when <paramref name="loc"/> is Nothing.
    ''' </summary>
    Public Function GetUpdateStageText(loc As AppLocalizations, stageKey As String, englishFallback As String) As String
        Return GetLocText(loc, stageKey, englishFallback)
    End Function

    ''' <summary>
    ''' Formats the localized download transfer progress label (downloaded MB, total MB, percentage).
    ''' </summary>
    Public Function FormatDownloadProgressText(loc As AppLocalizations, downloadedMb As String, totalMb As String, percent As String) As String
        Return GetLocText(
            loc,
            "update_stage_download_progress",
            "Downloaded {downloadedMb} MB of {totalMb} MB ({percent}%)",
            New Dictionary(Of String, String) From {
                {"downloadedMb", If(downloadedMb, "0.0")},
                {"totalMb", If(totalMb, "0.0")},
                {"percent", If(percent, "0")}
            }
        )
    End Function

    ''' <summary>
    ''' Builds the localized warning dialog shown when a manual update check throws an unexpected exception (TASK-0099).
    ''' </summary>
    Public Function BuildUpdateCheckFailedDialog(loc As AppLocalizations, errorDetail As String) As UpdateCheckDecision
        Dim cleanErr = If(String.IsNullOrWhiteSpace(errorDetail), "Unknown error", errorDetail.Trim())
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_check_failed_title",
            fallbackTitle:="Update Check",
            messageKey:="update_check_failed",
            fallbackMessage:="Failed to check for updates:" & vbCrLf & vbCrLf & "{error}",
            severity:=UpdateDialogSeverity.Warning,
            params:=New Dictionary(Of String, String) From {{"error", cleanErr}}
        )
    End Function

    ''' <summary>
    ''' Builds the localized informational dialog shown when an update is already running for this installation (TASK-0099).
    ''' </summary>
    Public Function BuildUpdateAlreadyInProgressDialog(loc As AppLocalizations) As UpdateCheckDecision
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_dialog_title",
            fallbackTitle:="HidaChat Update",
            messageKey:="update_already_in_progress",
            fallbackMessage:="An update is already in progress for this installation. Please wait for it to finish.",
            severity:=UpdateDialogSeverity.Information
        )
    End Function

    ''' <summary>
    ''' Builds the localized confirmation prompt asking the user to download and install an available update (TASK-0099).
    ''' </summary>
    Public Function BuildUpdateAvailablePromptDialog(loc As AppLocalizations, availableVersion As String) As UpdateCheckDecision
        Dim cleanVer = CleanVersionString(availableVersion)
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_available_title",
            fallbackTitle:="Update Available",
            messageKey:="update_available_prompt",
            fallbackMessage:="A new version of HidaChat (v{version}) is available!" & vbCrLf & vbCrLf & "Would you like to download and install the update now?",
            severity:=UpdateDialogSeverity.Question,
            params:=New Dictionary(Of String, String) From {{"version", cleanVer}}
        )
    End Function

    ''' <summary>
    ''' Builds the localized security error dialog shown when a release lacks a verifiable SHA-256 checksum (TASK-0099).
    ''' </summary>
    Public Function BuildMissingChecksumDialog(loc As AppLocalizations) As UpdateCheckDecision
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_integrity_failed_title",
            fallbackTitle:="Update Integrity Error",
            messageKey:="update_missing_checksum",
            fallbackMessage:="Cannot verify update integrity." & vbCrLf & vbCrLf & "No valid SHA-256 cryptographic checksum was provided with this version on GitHub." & vbCrLf & vbCrLf & "The update has been aborted for security reasons.",
            severity:=UpdateDialogSeverity.ErrorAlert
        )
    End Function

    ''' <summary>
    ''' Builds the localized error dialog shown when downloading the update archive fails or times out (TASK-0099).
    ''' </summary>
    Public Function BuildDownloadErrorDialog(loc As AppLocalizations, errorDetail As String) As UpdateCheckDecision
        Dim cleanErr = If(String.IsNullOrWhiteSpace(errorDetail), "Unknown error", errorDetail.Trim())
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_download_error_title",
            fallbackTitle:="Update Download Error",
            messageKey:="update_download_error",
            fallbackMessage:="Update download failed or timed out:" & vbCrLf & vbCrLf & "{error}",
            severity:=UpdateDialogSeverity.ErrorAlert,
            params:=New Dictionary(Of String, String) From {{"error", cleanErr}}
        )
    End Function

    ''' <summary>
    ''' Builds the localized security error dialog shown when the downloaded archive SHA-256 digest does not match (TASK-0099).
    ''' </summary>
    Public Function BuildChecksumMismatchDialog(loc As AppLocalizations, computedHash As String, expectedHash As String) As UpdateCheckDecision
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_integrity_failed_title",
            fallbackTitle:="Update Integrity Error",
            messageKey:="update_checksum_mismatch",
            fallbackMessage:="Update integrity check failed!" & vbCrLf & vbCrLf &
                "The SHA-256 cryptographic hash of the downloaded update file does not match the expected hash:" & vbCrLf & vbCrLf &
                "Computed: {computed}" & vbCrLf &
                "Expected: {expected}" & vbCrLf & vbCrLf &
                "The update has been aborted to ensure system safety.",
            severity:=UpdateDialogSeverity.ErrorAlert,
            params:=New Dictionary(Of String, String) From {
                {"computed", If(computedHash, String.Empty)},
                {"expected", If(expectedHash, String.Empty)}
            }
        )
    End Function

    ''' <summary>
    ''' Builds the localized security error dialog shown when Authenticode signature validation fails (TASK-0099).
    ''' </summary>
    Public Function BuildInvalidSignatureDialog(loc As AppLocalizations) As UpdateCheckDecision
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_integrity_failed_title",
            fallbackTitle:="Update Integrity Error",
            messageKey:="update_signature_invalid",
            fallbackMessage:="Digital signature verification failed on the update executable." & vbCrLf & vbCrLf & "The update has been aborted for security reasons.",
            severity:=UpdateDialogSeverity.ErrorAlert
        )
    End Function

    ''' <summary>
    ''' Builds the localized error dialog shown when installing an update fails (TASK-0099).
    ''' </summary>
    Public Function BuildInstallErrorDialog(loc As AppLocalizations, errorDetail As String) As UpdateCheckDecision
        Dim cleanErr = If(String.IsNullOrWhiteSpace(errorDetail), "Unknown error", errorDetail.Trim())
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_install_error_title",
            fallbackTitle:="Update Error",
            messageKey:="update_install_error",
            fallbackMessage:="An error occurred while installing the update:" & vbCrLf & vbCrLf & "{error}",
            severity:=UpdateDialogSeverity.ErrorAlert,
            params:=New Dictionary(Of String, String) From {{"error", cleanErr}}
        )
    End Function

    ''' <summary>
    ''' Builds the localized error dialog shown when an update installation error triggers a successful backup rollback (TASK-0099).
    ''' </summary>
    Public Function BuildRollbackSuccessDialog(loc As AppLocalizations, errorDetail As String) As UpdateCheckDecision
        Dim cleanErr = If(String.IsNullOrWhiteSpace(errorDetail), "Unknown error", errorDetail.Trim())
        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_install_error_title",
            fallbackTitle:="Update Error",
            messageKey:="update_rollback_success",
            fallbackMessage:="An error occurred while applying the update. The previous version of HidaChat was restored successfully:" & vbCrLf & vbCrLf & "{error}",
            severity:=UpdateDialogSeverity.ErrorAlert,
            params:=New Dictionary(Of String, String) From {{"error", cleanErr}}
        )
    End Function

    ''' <summary>
    ''' Verifies whether the current process has write permissions in the specified installation directory.
    ''' </summary>
    Public Function HasInstallDirectoryWritePermission(installDir As String) As Boolean
        If String.IsNullOrWhiteSpace(installDir) OrElse Not Directory.Exists(installDir) Then
            Return False
        End If

        Dim testFile = Path.Combine(installDir, $".update_test_{Guid.NewGuid():N}")
        Try
            File.WriteAllText(testFile, "test")
            Return True
        Catch
            Return False
        Finally
            Try
                If File.Exists(testFile) Then File.Delete(testFile)
            Catch
            End Try
        End Try
    End Function

    ''' <summary>
    ''' Resolves the extracted updater executable in <paramref name="tempDir"/> by checking the root
    ''' directory directly first and falling back to single-level lazy subdirectory enumeration (TASK-0120).
    ''' Returns <c>Nothing</c> when the executable is not present at root or one level deep.
    ''' </summary>
    Public Function ResolveExtractedUpdaterExecutable(
        tempDir As String,
        Optional exeFileName As String = "HidaChat.exe"
    ) As String
        If String.IsNullOrWhiteSpace(tempDir) OrElse String.IsNullOrWhiteSpace(exeFileName) Then
            Return Nothing
        End If
        If Not Directory.Exists(tempDir) Then
            Return Nothing
        End If

        Dim directExe = Path.Combine(tempDir, exeFileName)
        If File.Exists(directExe) Then
            Return directExe
        End If

        For Each subDir In Directory.EnumerateDirectories(tempDir)
            Dim candidateExe = Path.Combine(subDir, exeFileName)
            If File.Exists(candidateExe) Then
                Return candidateExe
            End If
        Next

        Return Nothing
    End Function

    ''' <summary>
    ''' Builds the localized warning dialog payload shown when the application lacks write permissions
    ''' in its portable installation directory (TASK-0121).
    ''' </summary>
    Public Function BuildInsufficientPermissionsDialog(loc As AppLocalizations, availableVersion As String) As UpdateCheckDecision
        Dim cleanVer = If(availableVersion, String.Empty)
        Dim fallbackMessage =
            "Cannot update automatically." & vbCrLf &
            "The application lacks write permissions in the installation directory." & vbCrLf & vbCrLf &
            "Please move the application to a writable user-owned folder (e.g. Documents, Desktop, or a USB drive)." & vbCrLf &
            "Avoid protected system paths such as C:\Program Files / C:\Programmi." & vbCrLf & vbCrLf &
            "Available version: v{version}"

        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_insufficient_permissions_title",
            fallbackTitle:="Insufficient Permissions",
            messageKey:="update_insufficient_permissions",
            fallbackMessage:=fallbackMessage,
            severity:=UpdateDialogSeverity.Warning,
            params:=New Dictionary(Of String, String) From {{"version", cleanVer}}
        )
    End Function

    ''' <summary>
    ''' Builds the localized error dialog shown when starting both the updater executable
    ''' and the fallback batch script fails after <c>ForceExitForUpdateAsync</c> (TASK-0122).
    ''' </summary>
    Public Function BuildUpdaterLaunchFailedDialog(loc As AppLocalizations, errorDetail As String) As UpdateCheckDecision
        Dim cleanErr = If(String.IsNullOrWhiteSpace(errorDetail), "Unknown error", errorDetail.Trim())
        Dim fallbackMessage =
            "Failed to launch the updater process or fallback script (for example, blocked by antivirus, security policy, or missing file):" & vbCrLf & vbCrLf &
            "{error}" & vbCrLf & vbCrLf &
            "HidaChat has already closed active sessions to prepare for the update and must close now." & vbCrLf & vbCrLf &
            "Would you like to restart HidaChat now?"

        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_launcher_failed_title",
            fallbackTitle:="Updater Launch Failed",
            messageKey:="update_launcher_failed_prompt",
            fallbackMessage:=fallbackMessage,
            severity:=UpdateDialogSeverity.ErrorAlert,
            params:=New Dictionary(Of String, String) From {{"error", cleanErr}}
        )
    End Function

    ''' <summary>
    ''' Builds the localized error dialog shown if restarting the current application binary
    ''' also fails after an updater launch failure (TASK-0122).
    ''' </summary>
    Public Function BuildUpdaterRestartFailedDialog(loc As AppLocalizations, errorDetail As String) As UpdateCheckDecision
        Dim cleanErr = If(String.IsNullOrWhiteSpace(errorDetail), "Unknown error", errorDetail.Trim())
        Dim fallbackMessage =
            "Unable to restart HidaChat automatically:" & vbCrLf & vbCrLf &
            "{error}" & vbCrLf & vbCrLf &
            "Please start HidaChat manually."

        Return CreateDialogDecision(
            loc:=loc,
            titleKey:="update_launcher_failed_title",
            fallbackTitle:="Updater Launch Failed",
            messageKey:="update_restart_failed",
            fallbackMessage:=fallbackMessage,
            severity:=UpdateDialogSeverity.ErrorAlert,
            params:=New Dictionary(Of String, String) From {{"error", cleanErr}}
        )
    End Function

    Private Function DefaultStartProcess(psi As ProcessStartInfo) As Boolean
        If psi Is Nothing Then Return False
        Using proc = Process.Start(psi)
            Return proc IsNot Nothing
        End Using
    End Function

    ''' <summary>
    ''' Attempts to start the compiled updater process and falls back to the resilient batch script
    ''' inside a protected try/catch flow, never throwing unhandled launch exceptions (TASK-0122).
    ''' </summary>
    Public Function LaunchUpdaterWithFallback(
        updaterExe As String,
        updaterArgs As String,
        sourceDir As String,
        installDir As String,
        latestVersion As String,
        callerPid As Integer,
        tempRoot As String,
        tempDir As String,
        tempZipPath As String,
        updateSessionId As String,
        logFilePath As String,
        loc As AppLocalizations,
        Optional startProcessFunc As Func(Of ProcessStartInfo, Boolean) = Nothing,
        Optional logAction As Action(Of String) = Nothing
    ) As UpdaterLaunchResult
        Dim launcher As Func(Of ProcessStartInfo, Boolean) = If(startProcessFunc, AddressOf DefaultStartProcess)

        Try
            If String.IsNullOrWhiteSpace(updaterExe) Then
                Throw New ArgumentException("Updater executable path is empty.", NameOf(updaterExe))
            End If

            Dim primaryPsi As New ProcessStartInfo With {
                .FileName = updaterExe,
                .Arguments = If(updaterArgs, String.Empty),
                .UseShellExecute = True
            }
            If Not launcher(primaryPsi) Then
                Throw New InvalidOperationException($"Process.Start returned no process handle for '{updaterExe}'.")
            End If

            Return New UpdaterLaunchResult With {
                .Outcome = UpdaterLaunchOutcome.PrimaryLaunched
            }
        Catch primaryEx As Exception
            logAction?.Invoke($"Failed to launch compiled updater process '{updaterExe}': {primaryEx.Message}. Falling back to resilient batch script.")

            Dim fallbackBatchPath = Path.Combine(
                If(String.IsNullOrWhiteSpace(tempRoot), Path.GetTempPath(), tempRoot),
                $"HidaChat_Update_{If(String.IsNullOrWhiteSpace(updateSessionId), Guid.NewGuid().ToString("N"), updateSessionId)}.bat"
            )

            Try
                Dim batchContent = UpdateScriptPolicy.GenerateUpdateBatchScript(
                    sourceDir:=sourceDir,
                    installDir:=installDir,
                    targetExeName:="HidaChat.exe",
                    latestVersion:=latestVersion,
                    callerPid:=callerPid,
                    tempDir:=tempDir,
                    tempZipPath:=tempZipPath,
                    logFilePath:=logFilePath
                )
                UpdateScriptPolicy.WriteUpdateBatchFile(fallbackBatchPath, batchContent)

                Dim fallbackPsi As New ProcessStartInfo With {
                    .FileName = "cmd.exe",
                    .Arguments = $"/c """"{fallbackBatchPath}""""",
                    .UseShellExecute = True
                }
                If Not launcher(fallbackPsi) Then
                    Throw New InvalidOperationException($"Process.Start returned no process handle for fallback script '{fallbackBatchPath}'.")
                End If

                Return New UpdaterLaunchResult With {
                    .Outcome = UpdaterLaunchOutcome.FallbackBatchLaunched,
                    .PrimaryError = primaryEx.Message,
                    .FallbackBatchPath = fallbackBatchPath
                }
            Catch fallbackEx As Exception
                Try
                    If File.Exists(fallbackBatchPath) Then File.Delete(fallbackBatchPath)
                Catch
                End Try

                Dim exeLabel = If(String.IsNullOrWhiteSpace(updaterExe), "HidaChat.exe", Path.GetFileName(updaterExe))
                Dim combinedError =
                    $"Primary updater ({exeLabel}): {primaryEx.Message}" & vbCrLf &
                    $"Fallback script: {fallbackEx.Message}"

                logAction?.Invoke($"CRITICAL: Both compiled updater and fallback batch script failed to start after ForceExitForUpdateAsync. {combinedError.Replace(vbCrLf, " | ")}")

                Dim failDialog = BuildUpdaterLaunchFailedDialog(loc, combinedError)
                Dim restartFailDialog = BuildUpdaterRestartFailedDialog(loc, String.Empty)

                Return New UpdaterLaunchResult With {
                    .Outcome = UpdaterLaunchOutcome.Failed,
                    .PrimaryError = primaryEx.Message,
                    .FallbackError = fallbackEx.Message,
                    .CombinedErrorDetail = combinedError,
                    .FallbackBatchPath = fallbackBatchPath,
                    .DialogTitle = failDialog.DialogTitle,
                    .DialogMessage = failDialog.DialogMessage,
                    .RestartFailedTitle = restartFailDialog.DialogTitle,
                    .RestartFailedMessage = restartFailDialog.DialogMessage
                }
            End Try
        End Try
    End Function

    ''' <summary>
    ''' Executes the post-shutdown updater handoff: launches the updater (with fallback), or on total failure
    ''' cleans up locks/temp artifacts, displays an explanatory error dialog offering application restart,
    ''' and cleanly terminates the process so it never remains in an orphan zombie state (TASK-0122).
    ''' </summary>
    Public Function ExecuteUpdaterHandoff(
        updaterExe As String,
        updaterArgs As String,
        sourceDir As String,
        installDir As String,
        latestVersion As String,
        callerPid As Integer,
        tempRoot As String,
        tempDir As String,
        tempZipPath As String,
        updateSessionId As String,
        logFilePath As String,
        loc As AppLocalizations,
        Optional onLaunchSucceeded As Action = Nothing,
        Optional cleanupBeforeDialogAction As Action = Nothing,
        Optional confirmRestartFunc As Func(Of String, String, Boolean) = Nothing,
        Optional showErrorAction As Action(Of String, String) = Nothing,
        Optional exitProcessAction As Action(Of Integer) = Nothing,
        Optional startProcessFunc As Func(Of ProcessStartInfo, Boolean) = Nothing,
        Optional logAction As Action(Of String) = Nothing
    ) As UpdaterLaunchResult
        Dim result = LaunchUpdaterWithFallback(
            updaterExe:=updaterExe,
            updaterArgs:=updaterArgs,
            sourceDir:=sourceDir,
            installDir:=installDir,
            latestVersion:=latestVersion,
            callerPid:=callerPid,
            tempRoot:=tempRoot,
            tempDir:=tempDir,
            tempZipPath:=tempZipPath,
            updateSessionId:=updateSessionId,
            logFilePath:=logFilePath,
            loc:=loc,
            startProcessFunc:=startProcessFunc,
            logAction:=logAction
        )

        If result.Succeeded Then
            onLaunchSucceeded?.Invoke()
            If exitProcessAction IsNot Nothing Then
                exitProcessAction(0)
            Else
                Environment.Exit(0)
            End If
            Return result
        End If

        ' Clean up locks, wait cursor, and temporary files before showing the modal prompt or restarting.
        If cleanupBeforeDialogAction IsNot Nothing Then
            Try
                cleanupBeforeDialogAction()
            Catch cleanupEx As Exception
                logAction?.Invoke($"Post-failure cleanup warning: {cleanupEx.Message}")
            End Try
        End If

        Dim shouldRestart As Boolean = False
        If confirmRestartFunc IsNot Nothing Then
            Try
                shouldRestart = confirmRestartFunc(result.DialogMessage, result.DialogTitle)
            Catch dialogEx As Exception
                logAction?.Invoke($"Updater failure dialog error: {dialogEx.Message}")
            End Try
        ElseIf showErrorAction IsNot Nothing Then
            Try
                showErrorAction(result.DialogMessage, result.DialogTitle)
            Catch dialogEx As Exception
                logAction?.Invoke($"Updater failure error dialog error: {dialogEx.Message}")
            End Try
        End If

        If shouldRestart Then
            result.RestartAttempted = True
            Dim launcher As Func(Of ProcessStartInfo, Boolean) = If(startProcessFunc, AddressOf DefaultStartProcess)
            Dim targetExe = If(String.IsNullOrWhiteSpace(installDir), String.Empty, Path.Combine(installDir, "HidaChat.exe"))
            Try
                If String.IsNullOrWhiteSpace(targetExe) Then
                    Throw New FileNotFoundException("Application executable path could not be resolved.", targetExe)
                End If
                Dim restartPsi As New ProcessStartInfo With {
                    .FileName = targetExe,
                    .WorkingDirectory = installDir,
                    .UseShellExecute = True
                }
                If Not launcher(restartPsi) Then
                    Throw New InvalidOperationException($"Process.Start returned no process handle for '{targetExe}'.")
                End If
                result.RestartSucceeded = True
                logAction?.Invoke($"Relaunched existing application binary after updater launch failure: '{targetExe}'.")
            Catch restartEx As Exception
                result.RestartSucceeded = False
                logAction?.Invoke($"Failed to restart HidaChat after updater launch failure: {restartEx.Message}")
                Dim restartDialog = BuildUpdaterRestartFailedDialog(loc, restartEx.Message)
                result.RestartFailedTitle = restartDialog.DialogTitle
                result.RestartFailedMessage = restartDialog.DialogMessage
                Try
                    showErrorAction?.Invoke(restartDialog.DialogMessage, restartDialog.DialogTitle)
                Catch
                End Try
            End Try
        End If

        If exitProcessAction IsNot Nothing Then
            exitProcessAction(1)
        Else
            Environment.Exit(1)
        End If

        Return result
    End Function

    ''' <summary>
    ''' Executes the update check workflow with latch protection, HTTP/network/asset classification,
    ''' localized dialog preparation for manual checks, and optional callback for update installation.
    ''' Only marks <see cref="UpdateCheckState.HasChecked"/> True after a successful check.
    ''' </summary>
    Public Async Function ExecuteUpdateCheckAsync(
        state As UpdateCheckState,
        httpClient As HttpClient,
        useBeta As Boolean,
        checkForUpdatesEnabled As Boolean,
        currentVersion As String,
        force As Boolean,
        loc As AppLocalizations,
        Optional onUpdateAvailableAsync As Func(Of UpdateReleaseInfo, Task) = Nothing,
        Optional cancellationToken As CancellationToken = Nothing,
        Optional logAction As Action(Of String) = Nothing
    ) As Task(Of UpdateCheckDecision)
        If state Is Nothing Then Throw New ArgumentNullException(NameOf(state))
        If httpClient Is Nothing Then Throw New ArgumentNullException(NameOf(httpClient))

        If Not force AndAlso state.HasChecked Then
            Return New UpdateCheckDecision With {
                .Outcome = UpdateCheckOutcome.SkippedAlreadyChecked
            }
        End If

        If Not state.TryEnterCheck() Then
            logAction?.Invoke("Concurrent update check skipped: another check or update is already in progress.")
            Dim busyDecision As New UpdateCheckDecision With {
                .Outcome = UpdateCheckOutcome.SkippedBusy,
                .ShouldNotifyUser = force
            }
            If force Then
                Dim busyDialog = BuildUpdateAlreadyInProgressDialog(loc)
                busyDecision.DialogTitle = busyDialog.DialogTitle
                busyDecision.DialogMessage = busyDialog.DialogMessage
                busyDecision.DialogSeverity = busyDialog.DialogSeverity
            End If
            Return busyDecision
        End If

        Try
            If Not force AndAlso Not checkForUpdatesEnabled Then
                logAction?.Invoke("Update check on launch is disabled by user.")
                Return New UpdateCheckDecision With {
                    .Outcome = UpdateCheckOutcome.SkippedDisabled
                }
            End If

            Dim apiUrl = If(useBeta, Constants.GitHubReleasesApiUrl, Constants.GitHubLatestReleaseApiUrl)
            Dim fetchResult = Await FetchReleaseAsync(httpClient, apiUrl, currentVersion, cancellationToken, logAction).ConfigureAwait(False)

            Select Case fetchResult.Status
                Case ReleaseFetchStatus.NetworkError
                    Dim detail = fetchResult.ErrorDetail
                    Dim netMsg = If(
                        String.IsNullOrWhiteSpace(detail),
                        GetLocText(loc, "update_check_failed_network", "Unable to check for updates. Please check your internet connection or try again later."),
                        GetLocText(
                            loc,
                            "update_check_failed_network_detail",
                            "Unable to check for updates. Please check your internet connection or try again later." & vbCrLf & vbCrLf & "Details: {error}",
                            New Dictionary(Of String, String) From {{"error", detail}}
                        )
                    )
                    Return New UpdateCheckDecision With {
                        .Outcome = UpdateCheckOutcome.NetworkError,
                        .ErrorDetail = detail,
                        .ShouldNotifyUser = force,
                        .DialogTitle = If(force, GetLocText(loc, "update_check_failed_title", "Update Check"), String.Empty),
                        .DialogMessage = If(force, netMsg, String.Empty),
                        .DialogSeverity = If(force, UpdateDialogSeverity.Warning, UpdateDialogSeverity.None),
                        .CheckSucceeded = False,
                        .ShouldScheduleStartupRetry = Not force
                    }

                Case ReleaseFetchStatus.Timeout
                    Return New UpdateCheckDecision With {
                        .Outcome = UpdateCheckOutcome.Timeout,
                        .ErrorDetail = fetchResult.ErrorDetail,
                        .ShouldNotifyUser = force,
                        .DialogTitle = If(force, GetLocText(loc, "update_check_failed_title", "Update Check"), String.Empty),
                        .DialogMessage = If(
                            force,
                            GetLocText(loc, "update_check_timeout", "The update check request timed out. Please check your internet connection and try again later."),
                            String.Empty
                        ),
                        .DialogSeverity = If(force, UpdateDialogSeverity.Warning, UpdateDialogSeverity.None),
                        .CheckSucceeded = False,
                        .ShouldScheduleStartupRetry = Not force
                    }

                Case ReleaseFetchStatus.RateLimited
                    Dim rateMsg As String
                    If Not String.IsNullOrWhiteSpace(fetchResult.RateLimitResetLocalTime) Then
                        rateMsg = GetLocText(
                            loc,
                            "update_check_rate_limited_reset",
                            "GitHub API rate limit exceeded (HTTP {code}). Unauthenticated update checks are limited to 60 requests per hour. Please try again after {resetTime}.",
                            New Dictionary(Of String, String) From {
                                {"code", fetchResult.HttpStatusCode.ToString()},
                                {"resetTime", fetchResult.RateLimitResetLocalTime}
                            }
                        )
                    Else
                        rateMsg = GetLocText(
                            loc,
                            "update_check_rate_limited",
                            "GitHub API rate limit exceeded (HTTP {code}). Unauthenticated update checks are limited to 60 requests per hour. Please try again later.",
                            New Dictionary(Of String, String) From {{"code", fetchResult.HttpStatusCode.ToString()}}
                        )
                    End If

                    Return New UpdateCheckDecision With {
                        .Outcome = UpdateCheckOutcome.RateLimited,
                        .HttpStatusCode = fetchResult.HttpStatusCode,
                        .HttpReasonPhrase = fetchResult.HttpReasonPhrase,
                        .RateLimitResetLocalTime = fetchResult.RateLimitResetLocalTime,
                        .ShouldNotifyUser = force,
                        .DialogTitle = If(force, GetLocText(loc, "update_check_failed_title", "Update Check"), String.Empty),
                        .DialogMessage = If(force, rateMsg, String.Empty),
                        .DialogSeverity = If(force, UpdateDialogSeverity.Warning, UpdateDialogSeverity.None),
                        .CheckSucceeded = False,
                        .ShouldScheduleStartupRetry = Not force
                    }

                Case ReleaseFetchStatus.NotFound
                    Return New UpdateCheckDecision With {
                        .Outcome = UpdateCheckOutcome.NotFound,
                        .HttpStatusCode = fetchResult.HttpStatusCode,
                        .HttpReasonPhrase = fetchResult.HttpReasonPhrase,
                        .ShouldNotifyUser = force,
                        .DialogTitle = If(force, GetLocText(loc, "update_check_failed_title", "Update Check"), String.Empty),
                        .DialogMessage = If(
                            force,
                            GetLocText(loc, "update_check_http_404", "No published release was found on GitHub for the selected update channel (HTTP 404)."),
                            String.Empty
                        ),
                        .DialogSeverity = If(force, UpdateDialogSeverity.Warning, UpdateDialogSeverity.None),
                        .CheckSucceeded = False,
                        .ShouldScheduleStartupRetry = False
                    }

                Case ReleaseFetchStatus.HttpError
                    Dim reasonText = If(String.IsNullOrWhiteSpace(fetchResult.HttpReasonPhrase), "HTTP Error", fetchResult.HttpReasonPhrase)
                    Dim httpMsg = GetLocText(
                        loc,
                        "update_check_http_error",
                        "GitHub returned an HTTP error while checking for updates: HTTP {code} ({reason}).",
                        New Dictionary(Of String, String) From {
                            {"code", fetchResult.HttpStatusCode.ToString()},
                            {"reason", reasonText}
                        }
                    )
                    Return New UpdateCheckDecision With {
                        .Outcome = UpdateCheckOutcome.HttpError,
                        .HttpStatusCode = fetchResult.HttpStatusCode,
                        .HttpReasonPhrase = fetchResult.HttpReasonPhrase,
                        .ShouldNotifyUser = force,
                        .DialogTitle = If(force, GetLocText(loc, "update_check_failed_title", "Update Check"), String.Empty),
                        .DialogMessage = If(force, httpMsg, String.Empty),
                        .DialogSeverity = If(force, UpdateDialogSeverity.Warning, UpdateDialogSeverity.None),
                        .CheckSucceeded = False,
                        .ShouldScheduleStartupRetry = Not force AndAlso fetchResult.HttpStatusCode >= 500
                    }

                Case ReleaseFetchStatus.ParseError
                    Dim parseMsg = GetLocText(
                        loc,
                        "update_check_failed",
                        "Failed to check for updates:" & vbCrLf & vbCrLf & "{error}",
                        New Dictionary(Of String, String) From {{"error", fetchResult.ErrorDetail}}
                    )
                    Return New UpdateCheckDecision With {
                        .Outcome = UpdateCheckOutcome.ParseError,
                        .ErrorDetail = fetchResult.ErrorDetail,
                        .ShouldNotifyUser = force,
                        .DialogTitle = If(force, GetLocText(loc, "update_check_failed_title", "Update Check"), String.Empty),
                        .DialogMessage = If(force, parseMsg, String.Empty),
                        .DialogSeverity = If(force, UpdateDialogSeverity.Warning, UpdateDialogSeverity.None),
                        .CheckSucceeded = False,
                        .ShouldScheduleStartupRetry = False
                    }

                Case ReleaseFetchStatus.NoZipAsset
                    Dim noAssetRelease = fetchResult.Release
                    Dim remoteVer = If(noAssetRelease IsNot Nothing, noAssetRelease.Version, String.Empty)
                    Dim noAssetCmp As Integer = 0
                    Dim hasValidNoAssetCmp = TryCompareVersions(remoteVer, currentVersion, noAssetCmp)
                    Dim isEqualNoAsset = (hasValidNoAssetCmp AndAlso noAssetCmp = 0) OrElse
                                         (Not String.IsNullOrWhiteSpace(remoteVer) AndAlso
                                          CleanVersionString(remoteVer).Equals(CleanVersionString(currentVersion), StringComparison.OrdinalIgnoreCase))

                    If isEqualNoAsset Then
                        state.MarkChecked()
                        Return New UpdateCheckDecision With {
                            .Outcome = UpdateCheckOutcome.UpToDate,
                            .Release = noAssetRelease,
                            .ShouldNotifyUser = force,
                            .DialogTitle = If(force, GetLocText(loc, "update_already_latest_title", "Up to Date"), String.Empty),
                            .DialogMessage = If(
                                force,
                                GetLocText(
                                    loc,
                                    "update_already_latest",
                                    "You already have the latest version (v{version})!",
                                    New Dictionary(Of String, String) From {{"version", currentVersion}}
                                ),
                                String.Empty
                            ),
                            .DialogSeverity = If(force, UpdateDialogSeverity.Information, UpdateDialogSeverity.None),
                            .CheckSucceeded = True
                        }
                    ElseIf Not String.IsNullOrWhiteSpace(remoteVer) AndAlso ((hasValidNoAssetCmp AndAlso noAssetCmp < 0) OrElse (Not hasValidNoAssetCmp AndAlso Not IsNewerVersion(remoteVer, currentVersion))) Then
                        state.MarkChecked()
                        Return New UpdateCheckDecision With {
                            .Outcome = UpdateCheckOutcome.RemoteOlderOrEqual,
                            .Release = noAssetRelease,
                            .ShouldNotifyUser = force,
                            .DialogTitle = If(force, GetLocText(loc, "update_no_new_version_title", "Update"), String.Empty),
                            .DialogMessage = If(
                                force,
                                GetLocText(
                                    loc,
                                    "update_no_new_version",
                                    "The remote version (v{remote}) is older than or equal to current version (v{current}).",
                                    New Dictionary(Of String, String) From {{"remote", remoteVer}, {"current", currentVersion}}
                                ),
                                String.Empty
                            ),
                            .DialogSeverity = If(force, UpdateDialogSeverity.Information, UpdateDialogSeverity.None),
                            .CheckSucceeded = True
                        }
                    Else
                        logAction?.Invoke("GitHub release found but no ZIP asset attached.")
                        Return New UpdateCheckDecision With {
                            .Outcome = UpdateCheckOutcome.NoZipAsset,
                            .Release = noAssetRelease,
                            .ShouldNotifyUser = force,
                            .DialogTitle = If(force, GetLocText(loc, "update_check_failed_title", "Update Check"), String.Empty),
                            .DialogMessage = If(
                                force,
                                GetLocText(loc, "update_no_asset", "No update package is attached to the remote release."),
                                String.Empty
                            ),
                            .DialogSeverity = If(force, UpdateDialogSeverity.Warning, UpdateDialogSeverity.None),
                            .CheckSucceeded = False,
                            .ShouldScheduleStartupRetry = False
                        }
                    End If

                Case ReleaseFetchStatus.Success
                    Dim releaseInfo = fetchResult.Release
                    Dim remoteVersion = releaseInfo.Version
                    logAction?.Invoke($"GitHub Release check: Current={currentVersion}, Remote={remoteVersion}")

                    state.MarkChecked()

                    Dim verCmp As Integer = 0
                    Dim hasValidCmp = TryCompareVersions(remoteVersion, currentVersion, verCmp)
                    Dim isUpToDate = (hasValidCmp AndAlso verCmp = 0) OrElse
                                     CleanVersionString(remoteVersion).Equals(CleanVersionString(currentVersion), StringComparison.OrdinalIgnoreCase)

                    If IsNewerVersion(remoteVersion, currentVersion) Then
                        If onUpdateAvailableAsync IsNot Nothing Then
                            Await onUpdateAvailableAsync(releaseInfo).ConfigureAwait(False)
                        End If
                        Return New UpdateCheckDecision With {
                            .Outcome = UpdateCheckOutcome.UpdateAvailable,
                            .Release = releaseInfo,
                            .CheckSucceeded = True
                        }
                    ElseIf isUpToDate Then
                        Return New UpdateCheckDecision With {
                            .Outcome = UpdateCheckOutcome.UpToDate,
                            .Release = releaseInfo,
                            .ShouldNotifyUser = force,
                            .DialogTitle = If(force, GetLocText(loc, "update_already_latest_title", "Up to Date"), String.Empty),
                            .DialogMessage = If(
                                force,
                                GetLocText(
                                    loc,
                                    "update_already_latest",
                                    "You already have the latest version (v{version})!",
                                    New Dictionary(Of String, String) From {{"version", currentVersion}}
                                ),
                                String.Empty
                            ),
                            .DialogSeverity = If(force, UpdateDialogSeverity.Information, UpdateDialogSeverity.None),
                            .CheckSucceeded = True
                        }
                    Else
                        Return New UpdateCheckDecision With {
                            .Outcome = UpdateCheckOutcome.RemoteOlderOrEqual,
                            .Release = releaseInfo,
                            .ShouldNotifyUser = force,
                            .DialogTitle = If(force, GetLocText(loc, "update_no_new_version_title", "Update"), String.Empty),
                            .DialogMessage = If(
                                force,
                                GetLocText(
                                    loc,
                                    "update_no_new_version",
                                    "The remote version (v{remote}) is older than or equal to current version (v{current}).",
                                    New Dictionary(Of String, String) From {{"remote", remoteVersion}, {"current", currentVersion}}
                                ),
                                String.Empty
                            ),
                            .DialogSeverity = If(force, UpdateDialogSeverity.Information, UpdateDialogSeverity.None),
                            .CheckSucceeded = True
                        }
                    End If

                Case Else
                    Return New UpdateCheckDecision With {
                        .Outcome = UpdateCheckOutcome.NetworkError,
                        .CheckSucceeded = False
                    }
            End Select
        Finally
            state.ExitCheck()
        End Try
    End Function

End Module
