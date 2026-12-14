Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Linq
Imports System.Net.Http
Imports System.Net.Http.Headers
Imports System.Text
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Threading.Tasks

    ''' <summary>
    ''' Risultato dettagliato di un'operazione di traduzione singola.
    ''' </summary>
    Public Class TranslationResult
        Public Property Success As Boolean
        Public Property TranslatedText As String
        Public Property ErrorMessage As String

        Public Shared Function Succeeded(text As String) As TranslationResult
            Return New TranslationResult With {
                .Success = True,
                .TranslatedText = text,
                .ErrorMessage = Nothing
            }
        End Function

        Public Shared Function Failed(errMsg As String, Optional fallbackText As String = "") As TranslationResult
            Return New TranslationResult With {
                .Success = False,
                .TranslatedText = fallbackText,
                .ErrorMessage = errMsg
            }
        End Function
    End Class

    ''' <summary>
    ''' Detailed result of a batch translation operation, including per-item success tracking.
    ''' </summary>
    Public Class TranslationBatchResult
        Public Property Success As Boolean
        Public Property Translations As List(Of String)
        Public Property ErrorMessage As String
        ''' <summary>
        ''' Per-item completion flags aligned with Translations; False entries must never be cached.
        ''' </summary>
        Public Property ItemSucceeded As List(Of Boolean)
        ''' <summary>
        ''' True when the provider already executed an atomic 1-by-1 fallback for failed items.
        ''' </summary>
        Public Property FallbackAttempted As Boolean

        Public Shared Function Succeeded(results As List(Of String), Optional itemSucceeded As List(Of Boolean) = Nothing, Optional fallbackAttempted As Boolean = False) As TranslationBatchResult
            Return New TranslationBatchResult With {
                .Success = True,
                .Translations = If(results, New List(Of String)()),
                .ErrorMessage = Nothing,
                .ItemSucceeded = itemSucceeded,
                .FallbackAttempted = fallbackAttempted
            }
        End Function

        Public Shared Function Failed(errMsg As String, Optional fallback As List(Of String) = Nothing, Optional itemSucceeded As List(Of Boolean) = Nothing, Optional fallbackAttempted As Boolean = False) As TranslationBatchResult
            Return New TranslationBatchResult With {
                .Success = False,
                .Translations = If(fallback, New List(Of String)()),
                .ErrorMessage = errMsg,
                .ItemSucceeded = itemSucceeded,
                .FallbackAttempted = fallbackAttempted
            }
        End Function
    End Class

    ''' <summary>
    ''' Pure batch translation protocol, structured item-ID parsing, separator collision/integrity checks,
    ''' and safe sequential fallback helpers (TASK-0085).
    ''' </summary>
    Public Module BatchTranslationPolicy
        Private ReadOnly SpacedHashCollisionRegex As New Regex("#\s*#\s*#", RegexOptions.Compiled)
        Private ReadOnly BatchSeparatorSplitRegex As New Regex("(?<!#)(?:(?:\r?\n[ \t]*|[ \t]+)###(?:\r?\n[ \t]*|[ \t]+)|^[ \t]*###(?:\r?\n[ \t]*|[ \t]+)|(?:\r?\n[ \t]*|[ \t]+)###[ \t]*$)(?!#)", RegexOptions.Compiled)
        Private ReadOnly AlteredHashLineRegex As New Regex("(?:^|\r?\n)[ \t]*(?:#[ \t]*){2,}(?:\r?\n|$)", RegexOptions.Compiled)

        ''' <summary>
        ''' Serializes a list of texts into a structured JSON array with zero-based item identifiers.
        ''' </summary>
        Public Function BuildStructuredBatchPayload(texts As IList(Of String)) As String
            If texts Is Nothing OrElse texts.Count = 0 Then Return "[]"
            Dim items As New List(Of Dictionary(Of String, Object))(texts.Count)
            For i As Integer = 0 To texts.Count - 1
                items.Add(New Dictionary(Of String, Object) From {
                    {"id", i},
                    {"text", If(texts(i), String.Empty)}
                })
            Next
            Return JsonSerializer.Serialize(items)
        End Function

        ''' <summary>
        ''' Parses and validates a structured JSON batch response keyed by item identifier (0..expectedCount-1).
        ''' Rejects malformed JSON, wrong counts, missing/duplicate/out-of-range IDs, and null entries.
        ''' </summary>
        Public Function TryParseStructuredBatchResponse(rawResponse As String, expectedCount As Integer, ByRef translations As List(Of String)) As Boolean
            translations = Nothing
            If expectedCount <= 0 OrElse String.IsNullOrWhiteSpace(rawResponse) Then Return False

            Dim trimmed = StripMarkdownCodeFence(rawResponse.Trim())
            If String.IsNullOrWhiteSpace(trimmed) Then Return False

            Try
                Using doc As JsonDocument = JsonDocument.Parse(trimmed)
                    Dim arrayElement As JsonElement
                    If doc.RootElement.ValueKind = JsonValueKind.Array Then
                        arrayElement = doc.RootElement
                    ElseIf doc.RootElement.ValueKind = JsonValueKind.Object Then
                        Dim foundArray As Boolean = False
                        For Each propName In {"translations", "items", "results"}
                            Dim candidate As JsonElement = Nothing
                            If doc.RootElement.TryGetProperty(propName, candidate) AndAlso candidate.ValueKind = JsonValueKind.Array Then
                                arrayElement = candidate
                                foundArray = True
                                Exit For
                            End If
                        Next
                        If Not foundArray Then Return False
                    Else
                        Return False
                    End If

                    If arrayElement.GetArrayLength() <> expectedCount Then Return False

                    Dim mapped(expectedCount - 1) As String
                    Dim seen(expectedCount - 1) As Boolean
                    Dim seenCount As Integer = 0

                    For Each item In arrayElement.EnumerateArray()
                        If item.ValueKind <> JsonValueKind.Object Then Return False

                        Dim idElement As JsonElement = Nothing
                        If Not item.TryGetProperty("id", idElement) OrElse idElement.ValueKind <> JsonValueKind.Number Then
                            Return False
                        End If

                        Dim idVal As Integer
                        If Not idElement.TryGetInt32(idVal) OrElse idVal < 0 OrElse idVal >= expectedCount Then
                            Return False
                        End If
                        If seen(idVal) Then Return False

                        Dim transElement As JsonElement = Nothing
                        Dim hasTrans = item.TryGetProperty("translation", transElement) OrElse
                                       item.TryGetProperty("translatedText", transElement) OrElse
                                       item.TryGetProperty("text", transElement)
                        If Not hasTrans OrElse transElement.ValueKind <> JsonValueKind.String Then
                            Return False
                        End If

                        Dim transStr = transElement.GetString()
                        If transStr Is Nothing Then Return False

                        seen(idVal) = True
                        mapped(idVal) = transStr
                        seenCount += 1
                    Next

                    If seenCount <> expectedCount Then Return False

                    translations = New List(Of String)(mapped)
                    Return True
                End Using
            Catch
                Return False
            End Try
        End Function

        Private Function StripMarkdownCodeFence(text As String) As String
            If Not text.StartsWith("```") Then Return text
            Dim lines = text.Split(New String() {vbCrLf, vbLf}, StringSplitOptions.None)
            If lines.Length >= 3 AndAlso lines(lines.Length - 1).Trim().StartsWith("```") Then
                Return String.Join(vbLf, lines, 1, lines.Length - 2).Trim()
            End If
            Return text
        End Function

        ''' <summary>
        ''' Detects whether any input text contains the textual batch separator or spaced hash patterns
        ''' that could collide during split reassembly.
        ''' </summary>
        Public Function HasSeparatorCollision(texts As IEnumerable(Of String), separator As String) As Boolean
            If texts Is Nothing OrElse String.IsNullOrEmpty(separator) Then Return False
            Dim trimmedSep = separator.Trim()
            If String.IsNullOrEmpty(trimmedSep) Then Return False
            For Each t In texts
                If t Is Nothing Then Continue For
                If t.Contains(trimmedSep) Then Return True
                If trimmedSep = "###" AndAlso SpacedHashCollisionRegex.IsMatch(t) Then Return True
            Next
            Return False
        End Function

        ''' <summary>
        ''' Splits a joined textual batch response and verifies exact part count, absence of residual
        ''' or altered separators, and non-empty translations for non-empty inputs.
        ''' </summary>
        Public Function TrySplitBatchResponse(translatedText As String, expectedCount As Integer, originalTexts As IList(Of String), ByRef parts As List(Of String)) As Boolean
            parts = Nothing
            If String.IsNullOrEmpty(translatedText) OrElse expectedCount <= 0 Then Return False
            If originalTexts Is Nothing OrElse originalTexts.Count <> expectedCount Then Return False

            Dim rawParts = BatchSeparatorSplitRegex.Split(translatedText)
            If rawParts.Length <> expectedCount Then Return False

            Dim cleaned As New List(Of String)(expectedCount)
            For i As Integer = 0 To expectedCount - 1
                Dim part = If(rawParts(i), String.Empty).Trim()
                If part.Contains("###") Then Return False
                If Not String.IsNullOrWhiteSpace(originalTexts(i)) AndAlso String.IsNullOrWhiteSpace(part) Then Return False
                If (originalTexts(i) Is Nothing OrElse Not originalTexts(i).Contains("#"c)) AndAlso AlteredHashLineRegex.IsMatch(part) Then
                    Return False
                End If
                cleaned.Add(part)
            Next

            parts = cleaned
            Return True
        End Function

        ''' <summary>
        ''' Executes safe 1-by-1 fallback translation for a chunk of items, recording per-item success flags
        ''' without marking failed HTTP calls as cacheable.
        ''' </summary>
        Public Async Function ExecuteSequentialFallbackAsync(
            provider As ITranslationProvider,
            chunkTexts As IList(Of String),
            chunkIndices As IList(Of Integer),
            allResults As List(Of String),
            itemSucceeded As List(Of Boolean),
            targetLang As String,
            delayMsBetweenItems As Integer,
            cancellationToken As CancellationToken
        ) As Task(Of String)
            Dim lastError As String = Nothing
            Dim networkCallCount As Integer = 0

            For j As Integer = 0 To chunkIndices.Count - 1
                Dim origIndex = chunkIndices(j)
                Dim origText = chunkTexts(j)
                If String.IsNullOrWhiteSpace(origText) Then
                    allResults(origIndex) = origText
                    itemSucceeded(origIndex) = True
                    Continue For
                End If

                If delayMsBetweenItems > 0 AndAlso networkCallCount > 0 Then
                    Await Task.Delay(delayMsBetweenItems, cancellationToken)
                End If
                networkCallCount += 1

                Dim singleRes = Await provider.TranslateSingleAsync(origText, targetLang, cancellationToken)
                If singleRes IsNot Nothing AndAlso singleRes.Success AndAlso singleRes.TranslatedText IsNot Nothing Then
                    allResults(origIndex) = singleRes.TranslatedText
                    itemSucceeded(origIndex) = True
                Else
                    allResults(origIndex) = origText
                    itemSucceeded(origIndex) = False
                    If singleRes IsNot Nothing AndAlso Not String.IsNullOrEmpty(singleRes.ErrorMessage) Then
                        lastError = singleRes.ErrorMessage
                    End If
                End If
            Next

            Return lastError
        End Function

        ''' <summary>
        ''' Builds the final TranslationBatchResult after all chunks complete, reporting Failed when every
        ''' non-empty item failed (e.g. HTTP errors).
        ''' </summary>
        Public Function FinalizeBatchResult(texts As IList(Of String), results As List(Of String), itemSucceeded As List(Of Boolean), fallbackAttempted As Boolean, lastError As String) As TranslationBatchResult
            Dim totalNonEmpty As Integer = 0
            Dim succeededNonEmpty As Integer = 0
            For i As Integer = 0 To texts.Count - 1
                If Not String.IsNullOrWhiteSpace(texts(i)) Then
                    totalNonEmpty += 1
                    If itemSucceeded(i) Then succeededNonEmpty += 1
                End If
            Next

            If totalNonEmpty > 0 AndAlso succeededNonEmpty = 0 Then
                Return TranslationBatchResult.Failed(If(String.IsNullOrEmpty(lastError), "Batch translation failed", lastError), results, itemSucceeded, fallbackAttempted)
            End If
            Return TranslationBatchResult.Succeeded(results, itemSucceeded, fallbackAttempted)
        End Function

        ''' <summary>
        ''' Executes chunked batch translation for any provider, skipping empty/whitespace items,
        ''' avoiding batch framing for single-item chunks, and falling back atomically 1-by-1
        ''' whenever the batch callback returns Nothing or a mismatched item count.
        ''' </summary>
        Public Async Function ExecuteChunkedBatchAsync(
            provider As ITranslationProvider,
            texts As IList(Of String),
            targetLang As String,
            maxChunkChars As Integer,
            maxChunkItems As Integer,
            chunkDelayMs As Integer,
            fallbackDelayMs As Integer,
            translateChunkAsync As Func(Of List(Of String), CancellationToken, Task(Of (Parts As List(Of String), ErrorMessage As String))),
            cancellationToken As CancellationToken
        ) As Task(Of TranslationBatchResult)
            If texts Is Nothing OrElse texts.Count = 0 Then
                Return TranslationBatchResult.Succeeded(New List(Of String)())
            End If

            Dim results As New List(Of String)(New String(texts.Count - 1) {})
            Dim itemSucceeded As New List(Of Boolean)(Enumerable.Repeat(False, texts.Count))

            Dim chunks As New List(Of (Texts As List(Of String), Indices As List(Of Integer)))()
            Dim curTexts As New List(Of String)()
            Dim curIndices As New List(Of Integer)()
            Dim curChars As Integer = 0

            For i As Integer = 0 To texts.Count - 1
                Dim item = texts(i)
                If String.IsNullOrWhiteSpace(item) Then
                    results(i) = item
                    itemSucceeded(i) = True
                    Continue For
                End If

                If curTexts.Count > 0 AndAlso (curChars + item.Length > maxChunkChars OrElse curTexts.Count >= maxChunkItems) Then
                    chunks.Add((curTexts, curIndices))
                    curTexts = New List(Of String)()
                    curIndices = New List(Of Integer)()
                    curChars = 0
                End If

                curTexts.Add(item)
                curIndices.Add(i)
                curChars += item.Length
            Next

            If curTexts.Count > 0 Then
                chunks.Add((curTexts, curIndices))
            End If

            Dim fallbackAttempted As Boolean = False
            Dim lastError As String = Nothing

            For c As Integer = 0 To chunks.Count - 1
                If c > 0 AndAlso chunkDelayMs > 0 Then
                    Await Task.Delay(chunkDelayMs, cancellationToken)
                End If

                Dim chunkTexts = chunks(c).Texts
                Dim chunkIndices = chunks(c).Indices

                If chunkTexts.Count = 1 Then
                    Dim singleRes = Await provider.TranslateSingleAsync(chunkTexts(0), targetLang, cancellationToken)
                    If singleRes IsNot Nothing AndAlso singleRes.Success AndAlso singleRes.TranslatedText IsNot Nothing Then
                        results(chunkIndices(0)) = singleRes.TranslatedText
                        itemSucceeded(chunkIndices(0)) = True
                    Else
                        results(chunkIndices(0)) = chunkTexts(0)
                        itemSucceeded(chunkIndices(0)) = False
                        If singleRes IsNot Nothing AndAlso Not String.IsNullOrEmpty(singleRes.ErrorMessage) Then
                            lastError = singleRes.ErrorMessage
                        End If
                    End If
                    Continue For
                End If

                Dim chunkOutcome = Await translateChunkAsync(chunkTexts, cancellationToken)
                If chunkOutcome.Parts IsNot Nothing AndAlso chunkOutcome.Parts.Count = chunkTexts.Count Then
                    For j As Integer = 0 To chunkIndices.Count - 1
                        results(chunkIndices(j)) = chunkOutcome.Parts(j)
                        itemSucceeded(chunkIndices(j)) = True
                    Next
                Else
                    If Not String.IsNullOrEmpty(chunkOutcome.ErrorMessage) Then
                        lastError = chunkOutcome.ErrorMessage
                    End If
                    fallbackAttempted = True
                    Dim fallbackErr = Await ExecuteSequentialFallbackAsync(provider, chunkTexts, chunkIndices, results, itemSucceeded, targetLang, fallbackDelayMs, cancellationToken)
                    If Not String.IsNullOrEmpty(fallbackErr) Then
                        lastError = fallbackErr
                    End If
                End If
            Next

            Return FinalizeBatchResult(texts, results, itemSucceeded, fallbackAttempted, lastError)
        End Function
    End Module

    ''' <summary>
    ''' Risultato del test di connettività verso il fornitore di traduzione.
    ''' </summary>
    Public Class TranslationTestResult
        Public Property Success As Boolean
        Public Property Message As String
        Public Property LatencyMs As Long

        Public Shared Function Succeeded(latencyMs As Long, Optional msg As String = "") As TranslationTestResult
            Return New TranslationTestResult With {
                .Success = True,
                .LatencyMs = latencyMs,
                .Message = msg
            }
        End Function

        Public Shared Function Failed(msg As String) As TranslationTestResult
            Return New TranslationTestResult With {
                .Success = False,
                .Message = msg,
                .LatencyMs = 0
            }
        End Function
    End Class

    ''' <summary>
    ''' Interfaccia unificata per i provider di traduzione (Cloud Google, LibreTranslate, Ollama, OpenAI-compatible).
    ''' </summary>
    Public Interface ITranslationProvider
        ReadOnly Property Id As String
        ReadOnly Property DisplayName As String
        ReadOnly Property IsSelfHosted As Boolean
        Function TranslateSingleAsync(text As String, targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationResult)
        Function TranslateBatchAsync(texts As List(Of String), targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationBatchResult)
        Function TestConnectionAsync(cancellationToken As CancellationToken) As Task(Of TranslationTestResult)
    End Interface

    ''' <summary>
    ''' Provider di traduzione predefinito basato su endpoint pubblico Google Translate.
    ''' </summary>
    ''' <summary>
    ''' Default translation provider based on public Google Translate endpoints with multi-endpoint failover and rate pacing (TASK-0128).
    ''' </summary>
    Public Class GoogleTranslationProvider
        Implements ITranslationProvider

        Private Shared ReadOnly _sharedInstance As New GoogleTranslationProvider()
        Public Shared ReadOnly Property Instance As GoogleTranslationProvider
            Get
                Return _sharedInstance
            End Get
        End Property

        ' Candidate public endpoints for Google Translate failover rotation (TASK-0128)
        Private Shared ReadOnly EndpointTemplates As String() = {
            "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={0}&dt=t&q={1}",
            "https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl={0}&q={1}",
            "https://translate.google.com/translate_a/single?client=at&sl=auto&tl={0}&dt=t&q={1}",
            "https://clients5.google.com/translate_a/single?client=gtx&sl=auto&tl={0}&dt=t&q={1}",
            "https://translate.googleapis.com/translate_a/single?client=dict-chrome-ex&sl=auto&tl={0}&dt=t&q={1}"
        }

        Private ReadOnly _endpointLock As New Object()
        Private _activeEndpointIndex As Integer = 0
        Private ReadOnly _httpClient As HttpClient

        Private Shared Function CreateDefaultHttpClient() As HttpClient
            Dim client As New HttpClient()
            client.Timeout = TimeSpan.FromSeconds(10)
            Try
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36")
                client.DefaultRequestHeaders.Accept.ParseAdd("*/*")
                client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("it-IT,it;q=0.9,en-US;q=0.8,en;q=0.7")
            Catch
            End Try
            Return client
        End Function

        Public Sub New(Optional httpClient As HttpClient = Nothing)
            If httpClient IsNot Nothing Then
                _httpClient = httpClient
                Try
                    If Not _httpClient.DefaultRequestHeaders.UserAgent.Any() Then
                        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36")
                    End If
                Catch
                End Try
            Else
                _httpClient = CreateDefaultHttpClient()
            End If
        End Sub

        Public ReadOnly Property Id As String Implements ITranslationProvider.Id
            Get
                Return "google"
            End Get
        End Property

        Public ReadOnly Property DisplayName As String Implements ITranslationProvider.DisplayName
            Get
                Return "Google Translate (Cloud)"
            End Get
        End Property

        Public ReadOnly Property IsSelfHosted As Boolean Implements ITranslationProvider.IsSelfHosted
            Get
                Return False
            End Get
        End Property

        ''' <summary>
        ''' Parses arbitrary Google Translate JSON response formats (3-level single?dt=t, 2-level dict-chrome-ex, or flat string arrays).
        ''' </summary>
        Public Shared Function TryParseGoogleResponse(jsonString As String, ByRef translatedText As String) As Boolean
            translatedText = Nothing
            If String.IsNullOrWhiteSpace(jsonString) Then Return False

            Try
                Using doc As JsonDocument = JsonDocument.Parse(jsonString)
                    Dim root = doc.RootElement
                    If root.ValueKind <> JsonValueKind.Array OrElse root.GetArrayLength() = 0 Then
                        Return False
                    End If

                    Dim first = root(0)

                    ' Format 1: translate_a/single?dt=t where root(0) is an array of segment arrays [[[ "part1", "orig1", ... ]]]
                    If first.ValueKind = JsonValueKind.Array Then
                        If first.GetArrayLength() > 0 AndAlso first(0).ValueKind = JsonValueKind.Array Then
                            Dim sb As New StringBuilder()
                            For Each part In first.EnumerateArray()
                                If part.ValueKind = JsonValueKind.Array AndAlso part.GetArrayLength() > 0 Then
                                    If part(0).ValueKind = JsonValueKind.String Then
                                        sb.Append(part(0).GetString())
                                    End If
                                End If
                            Next
                            If sb.Length > 0 Then
                                translatedText = sb.ToString()
                                Return True
                            End If
                        ' Format 2: translate_a/t?client=dict-chrome-ex where root is an array of pairs [["part1", "lang"], ["part2", "lang"]]
                        ElseIf first.GetArrayLength() > 0 AndAlso first(0).ValueKind = JsonValueKind.String Then
                            Dim sb As New StringBuilder()
                            For Each item In root.EnumerateArray()
                                If item.ValueKind = JsonValueKind.Array AndAlso item.GetArrayLength() > 0 Then
                                    If item(0).ValueKind = JsonValueKind.String Then
                                        sb.Append(item(0).GetString())
                                    End If
                                End If
                            Next
                            If sb.Length > 0 Then
                                translatedText = sb.ToString()
                                Return True
                            End If
                        End If
                    ' Format 3: Flat array of strings ["translatedText", "lang"]
                    ElseIf first.ValueKind = JsonValueKind.String Then
                        translatedText = first.GetString()
                        Return True
                    End If
                End Using
            Catch
                Return False
            End Try

            Return False
        End Function

        Public Async Function TranslateSingleAsync(text As String, targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationResult) Implements ITranslationProvider.TranslateSingleAsync
            If String.IsNullOrEmpty(text) Then Return TranslationResult.Succeeded(text)

            Dim encodedText = Uri.EscapeDataString(text)
            Dim encodedLang = Uri.EscapeDataString(targetLang)
            Dim totalEndpoints = EndpointTemplates.Length
            Dim startIndex As Integer
            SyncLock _endpointLock
                startIndex = _activeEndpointIndex
            End SyncLock

            Dim lastError As String = "No endpoints attempted"
            Dim encountered429 As Boolean = False

            ' Try each candidate endpoint starting from the currently active one (TASK-0128)
            For attempt As Integer = 0 To totalEndpoints - 1
                Dim currentIndex = (startIndex + attempt) Mod totalEndpoints
                Dim url = String.Format(EndpointTemplates(currentIndex), encodedLang, encodedText)

                Try
                    Using req As New HttpRequestMessage(HttpMethod.Get, url)
                        Using response = Await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                            If response.IsSuccessStatusCode Then
                                Dim jsonString = Await response.Content.ReadAsStringAsync(cancellationToken)
                                Dim parsedTranslation As String = Nothing
                                If TryParseGoogleResponse(jsonString, parsedTranslation) Then
                                    SyncLock _endpointLock
                                        _activeEndpointIndex = currentIndex
                                    End SyncLock
                                    Return TranslationResult.Succeeded(parsedTranslation)
                                Else
                                    lastError = "Unrecognized Google Translate response format"
                                End If
                            ElseIf response.StatusCode = Net.HttpStatusCode.TooManyRequests Then
                                encountered429 = True
                                lastError = "Google Translate HTTP 429 (Rate limit reached)"
                                ' Failover immediately to alternate endpoint upon receiving 429
                            Else
                                lastError = $"Google Translate HTTP {CInt(response.StatusCode)}"
                            End If
                        End Using
                    End Using
                Catch ex As OperationCanceledException
                    Throw
                Catch ex As Exception
                    lastError = $"Google Translate error ({currentIndex}): {ex.Message}"
                End Try
            Next

            ' If all endpoints were rate-limited with 429, apply exponential backoff and retry once on alternate endpoint
            If encountered429 Then
                Try
                    Await Task.Delay(500, cancellationToken)
                    Dim fallbackIndex = (startIndex + 1) Mod totalEndpoints
                    Dim retryUrl = String.Format(EndpointTemplates(fallbackIndex), encodedLang, encodedText)
                    Using req As New HttpRequestMessage(HttpMethod.Get, retryUrl)
                        Using response = Await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                            If response.IsSuccessStatusCode Then
                                Dim jsonString = Await response.Content.ReadAsStringAsync(cancellationToken)
                                Dim parsedTranslation As String = Nothing
                                If TryParseGoogleResponse(jsonString, parsedTranslation) Then
                                    SyncLock _endpointLock
                                        _activeEndpointIndex = fallbackIndex
                                    End SyncLock
                                    Return TranslationResult.Succeeded(parsedTranslation)
                                End If
                            End If
                        End Using
                    End Using
                Catch ex As OperationCanceledException
                    Throw
                Catch
                End Try
            End If

            Return TranslationResult.Failed(lastError, text)
        End Function

        Public Async Function TranslateBatchAsync(texts As List(Of String), targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationBatchResult) Implements ITranslationProvider.TranslateBatchAsync
            Const separator As String = vbLf & "###" & vbLf
            ' Keep chunks under ~1500 chars to avoid HTTP 414 URI Too Long, with 150ms pacing between chunks and 100ms on fallback.
            Return Await BatchTranslationPolicy.ExecuteChunkedBatchAsync(
                Me,
                texts,
                targetLang,
                maxChunkChars:=1500,
                maxChunkItems:=25,
                chunkDelayMs:=150,
                fallbackDelayMs:=100,
                translateChunkAsync:=Async Function(chunkTexts, ct)
                                         If BatchTranslationPolicy.HasSeparatorCollision(chunkTexts, separator) Then
                                             Return (Nothing, Nothing)
                                         End If
                                         Dim combined = String.Join(separator, chunkTexts)
                                         Dim res = Await TranslateSingleAsync(combined, targetLang, ct)
                                         If res IsNot Nothing AndAlso res.Success AndAlso Not String.IsNullOrEmpty(res.TranslatedText) Then
                                             Dim parts As List(Of String) = Nothing
                                             If BatchTranslationPolicy.TrySplitBatchResponse(res.TranslatedText, chunkTexts.Count, chunkTexts, parts) Then
                                                 Return (parts, Nothing)
                                             End If
                                         End If
                                         Return (Nothing, If(res IsNot Nothing, res.ErrorMessage, Nothing))
                                     End Function,
                cancellationToken:=cancellationToken)
        End Function

        ''' <summary>
        ''' Detects whether any of the texts to translate contains the separator string (TASK-0085).
        ''' </summary>
        Public Shared Function HasSeparatorCollision(texts As IEnumerable(Of String), separator As String) As Boolean
            Return BatchTranslationPolicy.HasSeparatorCollision(texts, separator)
        End Function

        Public Async Function TestConnectionAsync(cancellationToken As CancellationToken) As Task(Of TranslationTestResult) Implements ITranslationProvider.TestConnectionAsync
            Dim sw = Stopwatch.StartNew()
            Try
                Dim res = Await TranslateSingleAsync("Hello", "es", cancellationToken)
                sw.Stop()
                If res.Success AndAlso Not String.IsNullOrWhiteSpace(res.TranslatedText) Then
                    Return TranslationTestResult.Succeeded(sw.ElapsedMilliseconds, res.TranslatedText)
                Else
                    Return TranslationTestResult.Failed(res.ErrorMessage)
                End If
            Catch ex As Exception
                sw.Stop()
                Return TranslationTestResult.Failed($"Google Translate unreachable: {ex.Message}")
            End Try
        End Function
    End Class

    ''' <summary>
    ''' Provider per server LibreTranslate self-hosted o locale (porte tipiche 5000, endpoint /translate).
    ''' </summary>
    Public Class LibreTranslateProvider
        Implements ITranslationProvider

        Public Property ApiUrl As String
        Public Property ApiKey As String
        Private ReadOnly _httpClient As HttpClient

        Public Sub New(Optional apiUrl As String = "http://localhost:5000", Optional apiKey As String = "", Optional httpClient As HttpClient = Nothing)
            Me.ApiUrl = If(Not String.IsNullOrWhiteSpace(apiUrl), apiUrl.Trim(), "http://localhost:5000")
            Me.ApiKey = If(apiKey, "").Trim()
            _httpClient = If(httpClient, New HttpClient())
        End Sub

        Public ReadOnly Property Id As String Implements ITranslationProvider.Id
            Get
                Return "libretranslate"
            End Get
        End Property

        Public ReadOnly Property DisplayName As String Implements ITranslationProvider.DisplayName
            Get
                Return "LibreTranslate (Self-Hosted)"
            End Get
        End Property

        Public ReadOnly Property IsSelfHosted As Boolean Implements ITranslationProvider.IsSelfHosted
            Get
                Return True
            End Get
        End Property

        Private Function NormalizeEndpoint() As String
            Dim base = ApiUrl.TrimEnd("/"c)
            If Not base.EndsWith("/translate", StringComparison.OrdinalIgnoreCase) Then
                base &= "/translate"
            End If
            Return base
        End Function

        Public Async Function TranslateSingleAsync(text As String, targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationResult) Implements ITranslationProvider.TranslateSingleAsync
            If String.IsNullOrEmpty(text) Then Return TranslationResult.Succeeded(text)

            Dim endpoint = NormalizeEndpoint()
            Try
                Dim payload As New Dictionary(Of String, Object) From {
                    {"q", text},
                    {"source", "auto"},
                    {"target", targetLang.ToLowerInvariant()},
                    {"format", "text"}
                }
                If Not String.IsNullOrEmpty(ApiKey) Then
                    payload("api_key") = ApiKey
                End If

                Dim jsonBody = JsonSerializer.Serialize(payload)
                Using content As New StringContent(jsonBody, Encoding.UTF8, "application/json")
                    Using response = Await _httpClient.PostAsync(endpoint, content, cancellationToken)
                        Dim respText = Await response.Content.ReadAsStringAsync(cancellationToken)
                        If Not response.IsSuccessStatusCode Then
                            Return TranslationResult.Failed($"LibreTranslate HTTP {(CInt(response.StatusCode))}: {respText}", text)
                        End If

                        Using doc = JsonDocument.Parse(respText)
                            Dim root = doc.RootElement
                            If root.TryGetProperty("translatedText", Nothing) Then
                                Dim tt = root.GetProperty("translatedText")
                                If tt.ValueKind = JsonValueKind.String Then
                                    Return TranslationResult.Succeeded(tt.GetString())
                                End If
                            End If
                        End Using
                    End Using
                End Using
            Catch ex As Exception
                Return TranslationResult.Failed($"LibreTranslate unreachable ({endpoint}): {ex.Message}", text)
            End Try

            Return TranslationResult.Failed("Risposta LibreTranslate non valida", text)
        End Function

        Public Async Function TranslateBatchAsync(texts As List(Of String), targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationBatchResult) Implements ITranslationProvider.TranslateBatchAsync
            Return Await BatchTranslationPolicy.ExecuteChunkedBatchAsync(
                Me,
                texts,
                targetLang,
                maxChunkChars:=5000,
                maxChunkItems:=50,
                chunkDelayMs:=0,
                fallbackDelayMs:=0,
                translateChunkAsync:=Async Function(chunkTexts, ct)
                                         Dim endpoint = NormalizeEndpoint()
                                         Try
                                             Dim payload As New Dictionary(Of String, Object) From {
                                                 {"q", chunkTexts},
                                                 {"source", "auto"},
                                                 {"target", targetLang.ToLowerInvariant()},
                                                 {"format", "text"}
                                             }
                                             If Not String.IsNullOrEmpty(ApiKey) Then
                                                 payload("api_key") = ApiKey
                                             End If

                                             Dim jsonBody = JsonSerializer.Serialize(payload)
                                             Using content As New StringContent(jsonBody, Encoding.UTF8, "application/json")
                                                 Using response = Await _httpClient.PostAsync(endpoint, content, ct)
                                                     Dim respText = Await response.Content.ReadAsStringAsync(ct)
                                                     If Not response.IsSuccessStatusCode Then
                                                         Return (Nothing, $"LibreTranslate HTTP {CInt(response.StatusCode)}: {respText}")
                                                     End If

                                                     Using doc = JsonDocument.Parse(respText)
                                                         Dim root = doc.RootElement
                                                         Dim tt As JsonElement = Nothing
                                                         If root.TryGetProperty("translatedText", tt) AndAlso tt.ValueKind = JsonValueKind.Array AndAlso tt.GetArrayLength() = chunkTexts.Count Then
                                                             Dim list As New List(Of String)(chunkTexts.Count)
                                                             Dim valid As Boolean = True
                                                             For Each item In tt.EnumerateArray()
                                                                 If item.ValueKind <> JsonValueKind.String Then
                                                                     valid = False
                                                                     Exit For
                                                                 End If
                                                                 Dim strVal = item.GetString()
                                                                 If strVal Is Nothing Then
                                                                     valid = False
                                                                     Exit For
                                                                 End If
                                                                 list.Add(strVal)
                                                             Next
                                                             If valid AndAlso list.Count = chunkTexts.Count Then
                                                                 Return (list, Nothing)
                                                             End If
                                                         End If
                                                     End Using
                                                     Return (Nothing, "Invalid LibreTranslate batch response")
                                                 End Using
                                             End Using
                                         Catch ex As OperationCanceledException
                                             Throw
                                         Catch ex As Exception
                                             Debug.WriteLine($"[LibreTranslate] Batch call failed: {ex.Message}, falling back to sequential.")
                                             Return (Nothing, $"LibreTranslate unreachable ({endpoint}): {ex.Message}")
                                         End Try
                                     End Function,
                cancellationToken:=cancellationToken)
        End Function

        Public Async Function TestConnectionAsync(cancellationToken As CancellationToken) As Task(Of TranslationTestResult) Implements ITranslationProvider.TestConnectionAsync
            Dim sw = Stopwatch.StartNew()
            Try
                Dim res = Await TranslateSingleAsync("Hello", "es", cancellationToken)
                sw.Stop()
                If res.Success Then
                    Return TranslationTestResult.Succeeded(sw.ElapsedMilliseconds, res.TranslatedText)
                Else
                    Return TranslationTestResult.Failed(res.ErrorMessage)
                End If
            Catch ex As Exception
                sw.Stop()
                Return TranslationTestResult.Failed($"LibreTranslate unreachable: {ex.Message}")
            End Try
        End Function
    End Class

    ''' <summary>
    ''' Provider per istanza Ollama locale o su rete privata (default port 11434, endpoint /api/generate).
    ''' </summary>
    Public Class OllamaTranslationProvider
        Implements ITranslationProvider

        Public Property ApiUrl As String
        Public Property Model As String
        Private ReadOnly _httpClient As HttpClient

        Public Sub New(Optional apiUrl As String = "http://localhost:11434", Optional model As String = "llama3.2", Optional httpClient As HttpClient = Nothing)
            Me.ApiUrl = If(Not String.IsNullOrWhiteSpace(apiUrl), apiUrl.Trim(), "http://localhost:11434")
            Me.Model = If(Not String.IsNullOrWhiteSpace(model), model.Trim(), "llama3.2")
            _httpClient = If(httpClient, New HttpClient())
        End Sub

        Public ReadOnly Property Id As String Implements ITranslationProvider.Id
            Get
                Return "ollama"
            End Get
        End Property

        Public ReadOnly Property DisplayName As String Implements ITranslationProvider.DisplayName
            Get
                Return "Ollama (Local LLM)"
            End Get
        End Property

        Public ReadOnly Property IsSelfHosted As Boolean Implements ITranslationProvider.IsSelfHosted
            Get
                Return True
            End Get
        End Property

        Private Function NormalizeEndpoint() As String
            Dim base = ApiUrl.TrimEnd("/"c)
            If Not base.EndsWith("/api/generate", StringComparison.OrdinalIgnoreCase) Then
                base &= "/api/generate"
            End If
            Return base
        End Function

        Public Async Function TranslateSingleAsync(text As String, targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationResult) Implements ITranslationProvider.TranslateSingleAsync
            If String.IsNullOrEmpty(text) Then Return TranslationResult.Succeeded(text)

            Dim endpoint = NormalizeEndpoint()
            Try
                Dim promptText = $"Translate the following text into target language code '{targetLang}'. Output ONLY the raw translated text with NO explanations, NO introductory phrases, and NO surrounding quotes:\n\n{text}"
                Dim payload As New Dictionary(Of String, Object) From {
                    {"model", Model},
                    {"prompt", promptText},
                    {"stream", False},
                    {"options", New Dictionary(Of String, Object) From {
                        {"temperature", 0.1}
                    }}
                }

                Dim jsonBody = JsonSerializer.Serialize(payload)
                Using content As New StringContent(jsonBody, Encoding.UTF8, "application/json")
                    Using response = Await _httpClient.PostAsync(endpoint, content, cancellationToken)
                        Dim respText = Await response.Content.ReadAsStringAsync(cancellationToken)
                        If Not response.IsSuccessStatusCode Then
                            Return TranslationResult.Failed($"Ollama HTTP {(CInt(response.StatusCode))}: {respText}", text)
                        End If

                        Using doc = JsonDocument.Parse(respText)
                            Dim root = doc.RootElement
                            If root.TryGetProperty("response", Nothing) Then
                                Dim rawTrans = root.GetProperty("response").GetString()
                                If rawTrans IsNot Nothing Then
                                    Dim cleanTrans = CleanLlmOutput(rawTrans, text)
                                    Return TranslationResult.Succeeded(cleanTrans)
                                End If
                            End If
                        End Using
                    End Using
                End Using
            Catch ex As Exception
                Return TranslationResult.Failed($"Ollama unreachable ({endpoint}): {ex.Message}", text)
            End Try

            Return TranslationResult.Failed("Risposta Ollama non valida", text)
        End Function

        Private Shared Function CleanLlmOutput(raw As String, original As String) As String
            Dim s = raw.Trim()
            If s.StartsWith("```") Then
                Dim lines = s.Split(New String() {vbCrLf, vbLf}, StringSplitOptions.None)
                If lines.Length >= 3 Then
                    s = String.Join(vbLf, lines, 1, lines.Length - 2).Trim()
                End If
            End If
            If (s.StartsWith(""""c) AndAlso s.EndsWith(""""c)) AndAlso Not (original.StartsWith(""""c) AndAlso original.EndsWith(""""c)) Then
                s = s.Substring(1, s.Length - 2).Trim()
            End If
            Return s
        End Function

        Public Async Function TranslateBatchAsync(texts As List(Of String), targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationBatchResult) Implements ITranslationProvider.TranslateBatchAsync
            ' Prefer structured JSON batching with explicit item IDs, falling back to 1-by-1 on any mismatch or HTTP error.
            Return Await BatchTranslationPolicy.ExecuteChunkedBatchAsync(
                Me,
                texts,
                targetLang,
                maxChunkChars:=1500,
                maxChunkItems:=10,
                chunkDelayMs:=0,
                fallbackDelayMs:=0,
                translateChunkAsync:=Async Function(chunkTexts, ct)
                                         Dim endpoint = NormalizeEndpoint()
                                         Try
                                             Dim structuredInput = BatchTranslationPolicy.BuildStructuredBatchPayload(chunkTexts)
                                             Dim promptText = $"Translate each item's ""text"" field into target language code '{targetLang}'. Return ONLY a valid JSON array of objects in the exact form [{{""id"":0,""translation"":""...""}}] preserving every ""id"" (0 to {chunkTexts.Count - 1}) and with NO explanations:{vbLf}{structuredInput}"
                                             Dim payload As New Dictionary(Of String, Object) From {
                                                 {"model", Model},
                                                 {"prompt", promptText},
                                                 {"stream", False},
                                                 {"options", New Dictionary(Of String, Object) From {
                                                     {"temperature", 0.1}
                                                 }}
                                             }

                                             Dim jsonBody = JsonSerializer.Serialize(payload)
                                             Using content As New StringContent(jsonBody, Encoding.UTF8, "application/json")
                                                 Using response = Await _httpClient.PostAsync(endpoint, content, ct)
                                                     Dim respText = Await response.Content.ReadAsStringAsync(ct)
                                                     If Not response.IsSuccessStatusCode Then
                                                         Return (Nothing, $"Ollama HTTP {CInt(response.StatusCode)}: {respText}")
                                                     End If

                                                     Using doc = JsonDocument.Parse(respText)
                                                         Dim root = doc.RootElement
                                                         Dim respElement As JsonElement = Nothing
                                                         If root.TryGetProperty("response", respElement) AndAlso respElement.ValueKind = JsonValueKind.String Then
                                                             Dim rawTrans = respElement.GetString()
                                                             Dim parsed As List(Of String) = Nothing
                                                             If BatchTranslationPolicy.TryParseStructuredBatchResponse(rawTrans, chunkTexts.Count, parsed) Then
                                                                 Return (parsed, Nothing)
                                                             End If
                                                         End If
                                                     End Using
                                                     Return (Nothing, "Invalid Ollama structured batch response")
                                                 End Using
                                             End Using
                                         Catch ex As OperationCanceledException
                                             Throw
                                         Catch ex As Exception
                                             Debug.WriteLine($"[Ollama] Structured batch failed: {ex.Message}, falling back to sequential.")
                                             Return (Nothing, $"Ollama unreachable ({endpoint}): {ex.Message}")
                                         End Try
                                     End Function,
                cancellationToken:=cancellationToken)
        End Function

        Public Async Function TestConnectionAsync(cancellationToken As CancellationToken) As Task(Of TranslationTestResult) Implements ITranslationProvider.TestConnectionAsync
            Dim sw = Stopwatch.StartNew()
            Dim baseRoot = ApiUrl.TrimEnd("/"c)
            If baseRoot.EndsWith("/api/generate", StringComparison.OrdinalIgnoreCase) Then
                baseRoot = baseRoot.Substring(0, baseRoot.Length - "/api/generate".Length).TrimEnd("/"c)
            End If
            Dim tagsUrl = $"{baseRoot}/api/tags"

            Try
                Using response = Await _httpClient.GetAsync(tagsUrl, cancellationToken)
                    sw.Stop()
                    If response.IsSuccessStatusCode Then
                        Return TranslationTestResult.Succeeded(sw.ElapsedMilliseconds, $"Ollama online ({Model})")
                    Else
                        Return TranslationTestResult.Failed($"Ollama HTTP {(CInt(response.StatusCode))}")
                    End If
                End Using
            Catch ex As Exception
                sw.Stop()
                Return TranslationTestResult.Failed($"Ollama unreachable ({tagsUrl}): {ex.Message}")
            End Try
        End Function
    End Class

    ''' <summary>
    ''' Provider per endpoint compatibile OpenAI (LM Studio, LocalAI, vLLM, OpenAI API, Groq, ecc.).
    ''' </summary>
    Public Class OpenAiTranslationProvider
        Implements ITranslationProvider

        Public Property ApiUrl As String
        Public Property ApiKey As String
        Public Property Model As String
        Private ReadOnly _httpClient As HttpClient

        Public Sub New(Optional apiUrl As String = "http://localhost:1234/v1", Optional apiKey As String = "", Optional model As String = "gpt-4o-mini", Optional httpClient As HttpClient = Nothing)
            Me.ApiUrl = If(Not String.IsNullOrWhiteSpace(apiUrl), apiUrl.Trim(), "http://localhost:1234/v1")
            Me.ApiKey = If(apiKey, "").Trim()
            Me.Model = If(Not String.IsNullOrWhiteSpace(model), model.Trim(), "gpt-4o-mini")
            _httpClient = If(httpClient, New HttpClient())
        End Sub

        Public ReadOnly Property Id As String Implements ITranslationProvider.Id
            Get
                Return "openai"
            End Get
        End Property

        Public ReadOnly Property DisplayName As String Implements ITranslationProvider.DisplayName
            Get
                Return "OpenAI-Compatible (Custom Endpoint / Local)"
            End Get
        End Property

        Public ReadOnly Property IsSelfHosted As Boolean Implements ITranslationProvider.IsSelfHosted
            Get
                Dim uriObj As Uri = Nothing
                If Uri.TryCreate(ApiUrl, UriKind.Absolute, uriObj) Then
                    Return uriObj.IsLoopback OrElse uriObj.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                End If
                Return False
            End Get
        End Property

        Private Function NormalizeChatEndpoint() As String
            Dim base = ApiUrl.TrimEnd("/"c)
            If base.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) Then
                Return base
            ElseIf base.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) Then
                Return base & "/chat/completions"
            ElseIf Not base.Contains("/v1") Then
                Return base & "/v1/chat/completions"
            Else
                Return base & "/chat/completions"
            End If
        End Function

        Public Async Function TranslateSingleAsync(text As String, targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationResult) Implements ITranslationProvider.TranslateSingleAsync
            If String.IsNullOrEmpty(text) Then Return TranslationResult.Succeeded(text)

            Dim endpoint = NormalizeChatEndpoint()
            Try
                Dim payload As New Dictionary(Of String, Object) From {
                    {"model", Model},
                    {"messages", New Object() {
                        New Dictionary(Of String, String) From {
                            {"role", "system"},
                            {"content", $"You are a translation engine. Translate the user text into target language code '{targetLang}'. Output ONLY the raw direct translation without greetings, quotes, or markdown explanations."}
                        },
                        New Dictionary(Of String, String) From {
                            {"role", "user"},
                            {"content", text}
                        }
                    }},
                    {"temperature", 0.1}
                }

                Dim jsonBody = JsonSerializer.Serialize(payload)
                Using req As New HttpRequestMessage(HttpMethod.Post, endpoint)
                    req.Content = New StringContent(jsonBody, Encoding.UTF8, "application/json")
                    If Not String.IsNullOrEmpty(ApiKey) Then
                        req.Headers.Authorization = New AuthenticationHeaderValue("Bearer", ApiKey)
                    End If

                    Using response = Await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        Dim respText = Await response.Content.ReadAsStringAsync(cancellationToken)
                        If Not response.IsSuccessStatusCode Then
                            Return TranslationResult.Failed($"OpenAI API HTTP {(CInt(response.StatusCode))}: {respText}", text)
                        End If

                        Using doc = JsonDocument.Parse(respText)
                            Dim root = doc.RootElement
                            If root.TryGetProperty("choices", Nothing) Then
                                Dim choices = root.GetProperty("choices")
                                If choices.ValueKind = JsonValueKind.Array AndAlso choices.GetArrayLength() > 0 Then
                                    Dim firstChoice = choices(0)
                                    If firstChoice.TryGetProperty("message", Nothing) Then
                                        Dim msg = firstChoice.GetProperty("message")
                                        If msg.TryGetProperty("content", Nothing) Then
                                            Dim rawTrans = msg.GetProperty("content").GetString()
                                            If rawTrans IsNot Nothing Then
                                                Dim clean = rawTrans.Trim()
                                                If (clean.StartsWith(""""c) AndAlso clean.EndsWith(""""c)) AndAlso Not (text.StartsWith(""""c) AndAlso text.EndsWith(""""c)) Then
                                                    clean = clean.Substring(1, clean.Length - 2).Trim()
                                                End If
                                                Return TranslationResult.Succeeded(clean)
                                            End If
                                        End If
                                    End If
                                End If
                            End If
                        End Using
                    End Using
                End Using
            Catch ex As Exception
                Return TranslationResult.Failed($"OpenAI API unreachable ({endpoint}): {ex.Message}", text)
            End Try

            Return TranslationResult.Failed("Risposta OpenAI API non valida", text)
        End Function

        Public Async Function TranslateBatchAsync(texts As List(Of String), targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationBatchResult) Implements ITranslationProvider.TranslateBatchAsync
            ' Prefer structured JSON batching with explicit item IDs, falling back to 1-by-1 on any mismatch or HTTP error.
            Return Await BatchTranslationPolicy.ExecuteChunkedBatchAsync(
                Me,
                texts,
                targetLang,
                maxChunkChars:=1500,
                maxChunkItems:=10,
                chunkDelayMs:=0,
                fallbackDelayMs:=0,
                translateChunkAsync:=Async Function(chunkTexts, ct)
                                         Dim endpoint = NormalizeChatEndpoint()
                                         Try
                                             Dim structuredInput = BatchTranslationPolicy.BuildStructuredBatchPayload(chunkTexts)
                                             Dim payload As New Dictionary(Of String, Object) From {
                                                 {"model", Model},
                                                 {"messages", New Object() {
                                                     New Dictionary(Of String, String) From {
                                                         {"role", "system"},
                                                         {"content", $"You are a translation engine. Translate each item's ""text"" into target language code '{targetLang}'. Output ONLY a valid JSON array of objects [{{""id"":0,""translation"":""...""}}] preserving every ""id"" (0 to {chunkTexts.Count - 1}) with NO extra text or markdown."}
                                                     },
                                                     New Dictionary(Of String, String) From {
                                                         {"role", "user"},
                                                         {"content", structuredInput}
                                                     }
                                                 }},
                                                 {"temperature", 0.1}
                                             }

                                             Dim jsonBody = JsonSerializer.Serialize(payload)
                                             Using req As New HttpRequestMessage(HttpMethod.Post, endpoint)
                                                 req.Content = New StringContent(jsonBody, Encoding.UTF8, "application/json")
                                                 If Not String.IsNullOrEmpty(ApiKey) Then
                                                     req.Headers.Authorization = New AuthenticationHeaderValue("Bearer", ApiKey)
                                                 End If

                                                 Using response = Await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                                                     Dim respText = Await response.Content.ReadAsStringAsync(ct)
                                                     If Not response.IsSuccessStatusCode Then
                                                         Return (Nothing, $"OpenAI API HTTP {CInt(response.StatusCode)}: {respText}")
                                                     End If

                                                     Using doc = JsonDocument.Parse(respText)
                                                         Dim root = doc.RootElement
                                                         Dim choices As JsonElement = Nothing
                                                         If root.TryGetProperty("choices", choices) AndAlso choices.ValueKind = JsonValueKind.Array AndAlso choices.GetArrayLength() > 0 Then
                                                             Dim firstChoice = choices(0)
                                                             Dim msg As JsonElement = Nothing
                                                             Dim contentEl As JsonElement = Nothing
                                                             If firstChoice.TryGetProperty("message", msg) AndAlso msg.TryGetProperty("content", contentEl) AndAlso contentEl.ValueKind = JsonValueKind.String Then
                                                                 Dim rawTrans = contentEl.GetString()
                                                                 Dim parsed As List(Of String) = Nothing
                                                                 If BatchTranslationPolicy.TryParseStructuredBatchResponse(rawTrans, chunkTexts.Count, parsed) Then
                                                                     Return (parsed, Nothing)
                                                                 End If
                                                             End If
                                                         End If
                                                     End Using
                                                     Return (Nothing, "Invalid OpenAI structured batch response")
                                                 End Using
                                             End Using
                                         Catch ex As OperationCanceledException
                                             Throw
                                         Catch ex As Exception
                                             Debug.WriteLine($"[OpenAI] Structured batch failed: {ex.Message}, falling back to sequential.")
                                             Return (Nothing, $"OpenAI API unreachable ({endpoint}): {ex.Message}")
                                         End Try
                                     End Function,
                cancellationToken:=cancellationToken)
        End Function

        Public Async Function TestConnectionAsync(cancellationToken As CancellationToken) As Task(Of TranslationTestResult) Implements ITranslationProvider.TestConnectionAsync
            Dim sw = Stopwatch.StartNew()
            Dim baseRoot = ApiUrl.TrimEnd("/"c)
            If baseRoot.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) Then
                baseRoot = baseRoot.Substring(0, baseRoot.Length - "/chat/completions".Length).TrimEnd("/"c)
            End If
            Dim modelsUrl = $"{baseRoot}/models"

            Try
                Using req As New HttpRequestMessage(HttpMethod.Get, modelsUrl)
                    If Not String.IsNullOrEmpty(ApiKey) Then
                        req.Headers.Authorization = New AuthenticationHeaderValue("Bearer", ApiKey)
                    End If
                    Using response = Await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        sw.Stop()
                        If response.IsSuccessStatusCode Then
                            Return TranslationTestResult.Succeeded(sw.ElapsedMilliseconds, $"OpenAI endpoint online ({Model})")
                        Else
                            ' Fallback: prova traduzione di test se /models non è implementato (es. vLLM)
                            Dim testRes = Await TranslateSingleAsync("Hi", "es", cancellationToken)
                            If testRes.Success Then
                                Return TranslationTestResult.Succeeded(sw.ElapsedMilliseconds, $"OpenAI endpoint online ({Model})")
                            End If
                            Return TranslationTestResult.Failed($"HTTP {(CInt(response.StatusCode))}")
                        End If
                    End Using
                End Using
            Catch ex As Exception
                sw.Stop()
                Return TranslationTestResult.Failed($"OpenAI endpoint unreachable: {ex.Message}")
            End Try
        End Function
    End Class

    ''' <summary>
    ''' Modello dati di configurazione per la traduzione e la privacy (TODO #69).
    ''' </summary>
    Public Class TranslationConfig
        Public Property ProviderId As String = "google"
        Public Property PrivacyConsentAccepted As Boolean = False
        Public Property LibreTranslateUrl As String = "http://localhost:5000"
        Public Property LibreTranslateApiKey As String = ""
        Public Property OllamaUrl As String = "http://localhost:11434"
        Public Property OllamaModel As String = "llama3.2"
        Public Property OpenAiUrl As String = "http://localhost:1234/v1"
        Public Property OpenAiApiKey As String = ""
        Public Property OpenAiModel As String = "gpt-4o-mini"
    End Class

    ''' <summary>
    ''' Factory e registro per la risoluzione dinamica dei provider di traduzione.
    ''' </summary>
    Public Module TranslationProviderRegistry
        Public Function CreateProvider(config As TranslationConfig, Optional httpClient As HttpClient = Nothing) As ITranslationProvider
            If config Is Nothing Then Return GoogleTranslationProvider.Instance

            Select Case (If(config.ProviderId, "google")).ToLowerInvariant()
                Case "libretranslate"
                    Return New LibreTranslateProvider(config.LibreTranslateUrl, config.LibreTranslateApiKey, httpClient)
                Case "ollama"
                    Return New OllamaTranslationProvider(config.OllamaUrl, config.OllamaModel, httpClient)
                Case "openai"
                    Return New OpenAiTranslationProvider(config.OpenAiUrl, config.OpenAiApiKey, config.OpenAiModel, httpClient)
                Case Else
                    Return New GoogleTranslationProvider(httpClient)
            End Select
        End Function

        Public Function GetProviderDisplayName(providerId As String) As String
            Select Case (If(providerId, "google")).ToLowerInvariant()
                Case "libretranslate"
                    Return "LibreTranslate (Self-Hosted)"
                Case "ollama"
                    Return "Ollama (Local LLM)"
                Case "openai"
                    Return "OpenAI-Compatible / Custom Endpoint"
                Case Else
                    Return "Google Translate (Cloud)"
            End Select
        End Function
    End Module
