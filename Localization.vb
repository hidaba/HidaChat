Imports System.IO
Imports System.Net.Http
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports System.Threading.Tasks

''' <summary>
''' Modulo helper per la gestione del supporto multilingua e l'interrogazione dell'API di traduzione Google Translate.
''' </summary>
Public Module AppLanguages
    Private ReadOnly SharedHttpClient As New HttpClient()

    Private ReadOnly RtlCodes As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        "ar", "fa", "he", "iw", "ur", "yi", "ps", "sd", "ug", "syc"
    }

    ''' <summary>
    ''' Restituisce true se il codice lingua specificato utilizza l'orientamento di scrittura da destra a sinistra (RTL).
    ''' </summary>
    Public Function IsRtl(code As String) As Boolean
        If String.IsNullOrEmpty(code) Then Return False
        Dim baseCode = code.Split("-"c)(0)
        Return RtlCodes.Contains(baseCode)
    End Function

    ''' <summary>
    ''' Recupera l'elenco delle lingue supportate interrogando l'API REST di Google Translate.
    ''' </summary>
    Public Async Function FetchSupportedLanguages() As Task(Of List(Of LanguageInfo))
        Dim langs As New List(Of LanguageInfo)()
        Try
            Dim url = "https://translate.googleapis.com/translate_a/l?client=gtx&hl=en"
            Dim response = Await SharedHttpClient.GetStringAsync(url)
            Using doc As JsonDocument = JsonDocument.Parse(response)
                Dim tlElement As JsonElement = Nothing
                If doc.RootElement.TryGetProperty("tl", tlElement) Then
                    For Each prop In tlElement.EnumerateObject()
                        langs.Add(New LanguageInfo With {
                            .Code = prop.Name,
                            .Name = prop.Value.ToString()
                        })
                    Next
                    langs.Sort(Function(a, b) a.Name.CompareTo(b.Name))
                End If
            End Using
        Catch ex As Exception
            Debug.WriteLine($"Failed to fetch supported languages: {ex.Message}")
        End Try
        Return langs
    End Function
End Module

''' <summary>
''' Servizio singleton per la gestione della cache delle traduzioni (UI e messaggi chat) persistente su file disco.
''' Ottimizzato per mantenere in RAM ESCLUSIVAMENTE i dizionari della lingua attualmente attiva/impostata.
''' </summary>
Public Class TranslationCacheService
    Private Shared ReadOnly _instance As New TranslationCacheService()
    Public Shared ReadOnly Property Instance As TranslationCacheService
        Get
            Return _instance
        End Get
    End Property

    Private ReadOnly _httpClient As New HttpClient()
    Private ReadOnly _cacheLock As New Object()
    
    Private _activeLanguage As String = "en"
    Public ReadOnly Property ActiveLanguage As String
        Get
            Return _activeLanguage
        End Get
    End Property
    Private _activeUiTranslations As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
    Private _activeMessageTranslations As New Dictionary(Of String, String)(StringComparer.Ordinal)
    
    Private _dirty As Boolean = False
    Private _flushCts As CancellationTokenSource = Nothing

    ' Multi-provider support and privacy opt-in (TODO #69)
    Private _activeProvider As ITranslationProvider = GoogleTranslationProvider.Instance
    Private _privacyConsentAccepted As Boolean = False
    Private ReadOnly _persistToDisk As Boolean = True

    Private Sub New(Optional persistToDisk As Boolean = True)
        _persistToDisk = persistToDisk
    End Sub

    ''' <summary>
    ''' Creates an isolated in-memory TranslationCacheService instance for unit testing without touching disk files.
    ''' </summary>
    Public Shared Function CreateForTesting(Optional activeLanguage As String = "en") As TranslationCacheService
        Dim svc As New TranslationCacheService(persistToDisk:=False)
        svc._activeLanguage = If(String.IsNullOrWhiteSpace(activeLanguage), "en", activeLanguage.Trim().ToLowerInvariant())
        Return svc
    End Function

    ''' <summary>
    ''' Clears in-memory cached message translations for the active language.
    ''' </summary>
    Public Sub ClearMessageCache()
        SyncLock _cacheLock
            _activeMessageTranslations.Clear()
            _dirty = False
        End SyncLock
    End Sub

    ''' <summary>Percorso del file JSON per la persistenza delle traduzioni su disco.</summary>
    Public Shared ReadOnly Property CacheFilePath As String
        Get
            Dim dataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data")
            Dim dataPath = Path.Combine(dataDir, "translations_cache.json")
            If File.Exists(dataPath) Then Return dataPath

            Dim rootPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "translations_cache.json")
            If File.Exists(rootPath) Then
                Try
                    If Not Directory.Exists(dataDir) Then Directory.CreateDirectory(dataDir)
                    File.Move(rootPath, dataPath)
                    Return dataPath
                Catch
                    Return rootPath
                End Try
            End If

            If Not Directory.Exists(dataDir) Then
                Try
                    Directory.CreateDirectory(dataDir)
                Catch
                End Try
            End If
            Return dataPath
        End Get
    End Property

    ''' <summary>Indica se l'utente ha esplicitamente acconsentito all'invio dei messaggi non in cache al fornitore di traduzione (TODO #69).</summary>
    Public Property PrivacyConsentAccepted As Boolean
        Get
            SyncLock _cacheLock
                Return _privacyConsentAccepted
            End SyncLock
        End Get
        Set(value As Boolean)
            SyncLock _cacheLock
                _privacyConsentAccepted = value
            End SyncLock
        End Set
    End Property

    ''' <summary>Provider di traduzione attualmente configurato ed attivo (Google, LibreTranslate, Ollama, OpenAI-compatible).</summary>
    Public Property ActiveProvider As ITranslationProvider
        Get
            SyncLock _cacheLock
                Return If(_activeProvider, GoogleTranslationProvider.Instance)
            End SyncLock
        End Get
        Set(value As ITranslationProvider)
            SyncLock _cacheLock
                _activeProvider = If(value, GoogleTranslationProvider.Instance)
            End SyncLock
        End Set
    End Property

    ''' <summary>
    ''' Configura il provider e lo stato di consenso privacy del servizio di traduzione (TODO #69).
    ''' </summary>
    Public Sub Configure(config As TranslationConfig)
        If config Is Nothing Then Return
        SyncLock _cacheLock
            _privacyConsentAccepted = config.PrivacyConsentAccepted
            _activeProvider = TranslationProviderRegistry.CreateProvider(config, _httpClient)
        End SyncLock
    End Sub

    ''' <summary>
    ''' Imposta la lingua attiva, scarica su disco eventuali modifiche della lingua precedente,
    ''' rilascia dalla memoria RAM i dizionari non utilizzati e carica solo quelli della nuova lingua.
    ''' </summary>
    Public Async Function SetActiveLanguageAsync(langCode As String) As Task
        If String.IsNullOrWhiteSpace(langCode) Then langCode = "en"

        ' Flush immediato se c'erano modifiche pendenti sulla vecchia lingua
        If _dirty Then
            Await FlushCacheImmediateAsync()
        End If

        SyncLock _cacheLock
            _activeLanguage = langCode.ToLowerInvariant()
            _activeUiTranslations.Clear()
            _activeMessageTranslations.Clear()
        End SyncLock

        ' Carica i dati per la lingua attiva dal file persistente
        Await LoadActiveLanguageFromDiskAsync(_activeLanguage)

        ' Integra i valori UI predefiniti
        SyncLock _cacheLock
            Dim sourceDict As Dictionary(Of String, String) = Nothing
            Select Case _activeLanguage
                Case "it"
                    sourceDict = AppLocalizations.ItStrings
                Case "fr"
                    sourceDict = AppLocalizations.FrStrings
                Case "es"
                    sourceDict = AppLocalizations.EsStrings
                Case "de"
                    sourceDict = AppLocalizations.DeStrings
                Case Else
                    sourceDict = AppLocalizations.EnStrings
            End Select

            If sourceDict IsNot Nothing Then
                For Each kvp In sourceDict
                    If Not _activeUiTranslations.ContainsKey(kvp.Key) Then
                        _activeUiTranslations(kvp.Key) = kvp.Value
                    End If
                Next
            End If
        End SyncLock
    End Function

    ''' <summary>
    ''' Restituisce un'istanza di AppLocalizations configurata con le traduzioni correnti in RAM.
    ''' </summary>
    Public Function GetActiveLocalizations() As AppLocalizations
        SyncLock _cacheLock
            Return New AppLocalizations(_activeUiTranslations) With {.CurrentLanguage = _activeLanguage}
        End SyncLock
    End Function

    Private Async Function LoadActiveLanguageFromDiskAsync(langCode As String) As Task
        Dim filePath = CacheFilePath
        If Not File.Exists(filePath) Then Return

        Try
            Dim jsonContent = Await File.ReadAllTextAsync(filePath)
            If String.IsNullOrWhiteSpace(jsonContent) Then Return

            Using doc As JsonDocument = JsonDocument.Parse(jsonContent)
                Dim root = doc.RootElement

                SyncLock _cacheLock
                    ' 1. Lettura traduzioni UI ("ui" -> langCode)
                    Dim uiElement As JsonElement = Nothing
                    If root.TryGetProperty("ui", uiElement) AndAlso uiElement.ValueKind = JsonValueKind.Object Then
                        Dim langUiElement As JsonElement = Nothing
                        If uiElement.TryGetProperty(langCode, langUiElement) AndAlso langUiElement.ValueKind = JsonValueKind.Object Then
                            For Each prop In langUiElement.EnumerateObject()
                                _activeUiTranslations(prop.Name) = prop.Value.GetString()
                            Next
                        End If
                    End If

                    ' 2. Retrocompatibilità: "cached_translations" -> langCode
                    Dim cachedElement As JsonElement = Nothing
                    If root.TryGetProperty("cached_translations", cachedElement) AndAlso cachedElement.ValueKind = JsonValueKind.Object Then
                        Dim langCachedElement As JsonElement = Nothing
                        If cachedElement.TryGetProperty(langCode, langCachedElement) AndAlso langCachedElement.ValueKind = JsonValueKind.Object Then
                            For Each prop In langCachedElement.EnumerateObject()
                                If Not _activeUiTranslations.ContainsKey(prop.Name) Then
                                    _activeUiTranslations(prop.Name) = prop.Value.GetString()
                                End If
                            Next
                        End If
                    End If

                    ' 3. Lettura messaggi chat/DOM tradotti ("messages" -> langCode)
                    Dim msgElement As JsonElement = Nothing
                    If root.TryGetProperty("messages", msgElement) AndAlso msgElement.ValueKind = JsonValueKind.Object Then
                        Dim langMsgElement As JsonElement = Nothing
                        If msgElement.TryGetProperty(langCode, langMsgElement) AndAlso langMsgElement.ValueKind = JsonValueKind.Object Then
                            For Each prop In langMsgElement.EnumerateObject()
                                _activeMessageTranslations(prop.Name) = prop.Value.GetString()
                            Next
                        End If
                    End If
                End SyncLock
            End Using
        Catch ex As Exception
            Debug.WriteLine($"[TranslationCacheService] Error reading cache from disk: {ex.Message}")
        End Try
    End Function

    ''' <summary>
    ''' Recupera una traduzione messaggio memorizzata in cache se presente.
    ''' </summary>
    Public Function TryGetCachedMessage(text As String, targetLang As String, ByRef translatedText As String) As Boolean
        If String.IsNullOrEmpty(text) Then
            translatedText = text
            Return True
        End If

        SyncLock _cacheLock
            If String.Equals(targetLang, _activeLanguage, StringComparison.OrdinalIgnoreCase) Then
                Return _activeMessageTranslations.TryGetValue(text, translatedText)
            End If
        End SyncLock

        translatedText = Nothing
        Return False
    End Function

    ''' <summary>
    ''' Salva una traduzione messaggio nella cache e pianifica la persistenza su disco con debounce.
    ''' </summary>
    Public Sub CacheMessage(text As String, translatedText As String, targetLang As String)
        If String.IsNullOrEmpty(text) OrElse String.IsNullOrEmpty(translatedText) Then Return

        SyncLock _cacheLock
            If String.Equals(targetLang, _activeLanguage, StringComparison.OrdinalIgnoreCase) Then
                _activeMessageTranslations(text) = translatedText
                _dirty = True
            End If
        End SyncLock

        If _dirty AndAlso _persistToDisk Then
            ScheduleFlushDebounced()
        End If
    End Sub

    ''' <summary>
    ''' Stores multiple message translations in cache in a single operation.
    ''' </summary>
    Public Sub CacheMessagesBatch(items As IEnumerable(Of KeyValuePair(Of String, String)), targetLang As String)
        SyncLock _cacheLock
            If String.Equals(targetLang, _activeLanguage, StringComparison.OrdinalIgnoreCase) Then
                For Each item In items
                    If Not String.IsNullOrEmpty(item.Key) AndAlso Not String.IsNullOrEmpty(item.Value) Then
                        _activeMessageTranslations(item.Key) = item.Value
                        _dirty = True
                    End If
                Next
            End If
        End SyncLock

        If _dirty AndAlso _persistToDisk Then
            ScheduleFlushDebounced()
        End If
    End Sub

    Private Sub ScheduleFlushDebounced()
        If Not _persistToDisk Then Return
        If _flushCts IsNot Nothing Then
            Try
                _flushCts.Cancel()
                _flushCts.Dispose()
            Catch
            End Try
        End If

        _flushCts = New CancellationTokenSource()
        Dim token = _flushCts.Token

        Dim ignore = Task.Run(Async Function()
            Try
                Await Task.Delay(500, token)
                If token.IsCancellationRequested Then Return
                Await FlushCacheImmediateAsync()
            Catch ex As OperationCanceledException
                ' Operazione annullata per nuovo arrivo dati
            Catch ex As Exception
                Debug.WriteLine($"[TranslationCacheService] Debounced flush error: {ex.Message}")
            End Try
        End Function)
    End Sub

    ''' <summary>
    ''' Scrive immediatamente su file disco lo stato della cache unificandolo ai dati già esistenti.
    ''' </summary>
    Public Async Function FlushCacheImmediateAsync() As Task
        If Not _persistToDisk Then Return
        Dim currentLang As String
        Dim uiCopy As Dictionary(Of String, String)
        Dim msgCopy As Dictionary(Of String, String)

        SyncLock _cacheLock
            If Not _dirty Then Return
            _dirty = False
            currentLang = _activeLanguage
            uiCopy = New Dictionary(Of String, String)(_activeUiTranslations)
            msgCopy = New Dictionary(Of String, String)(_activeMessageTranslations)
        End SyncLock

        Dim filePath = CacheFilePath
        Try
            ' Carica l'intero file esistente per non sovrascrivere altre lingue memorizzate su disco
            Dim fullData As New Dictionary(Of String, Object)()
            Dim allUi As New Dictionary(Of String, Dictionary(Of String, String))(StringComparer.OrdinalIgnoreCase)
            Dim allMessages As New Dictionary(Of String, Dictionary(Of String, String))(StringComparer.OrdinalIgnoreCase)

            If File.Exists(filePath) Then
                Try
                    Dim existingJson = Await File.ReadAllTextAsync(filePath)
                    If Not String.IsNullOrWhiteSpace(existingJson) Then
                        Using doc As JsonDocument = JsonDocument.Parse(existingJson)
                            Dim root = doc.RootElement

                            Dim uiEl As JsonElement = Nothing
                            If root.TryGetProperty("ui", uiEl) AndAlso uiEl.ValueKind = JsonValueKind.Object Then
                                For Each langProp In uiEl.EnumerateObject()
                                    Dim dict As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
                                    For Each item In langProp.Value.EnumerateObject()
                                        dict(item.Name) = item.Value.GetString()
                                    Next
                                    allUi(langProp.Name) = dict
                                Next
                            End If

                            Dim msgEl As JsonElement = Nothing
                            If root.TryGetProperty("messages", msgEl) AndAlso msgEl.ValueKind = JsonValueKind.Object Then
                                For Each langProp In msgEl.EnumerateObject()
                                    Dim dict As New Dictionary(Of String, String)(StringComparer.Ordinal)
                                    For Each item In langProp.Value.EnumerateObject()
                                        dict(item.Name) = item.Value.GetString()
                                    Next
                                    allMessages(langProp.Name) = dict
                                Next
                            End If
                        End Using
                    End If
                Catch ex As Exception
                    Debug.WriteLine($"[TranslationCacheService] Read before write warning: {ex.Message}")
                End Try
            End If

            ' Aggiorna la sezione della lingua attiva
            allUi(currentLang) = uiCopy
            allMessages(currentLang) = msgCopy

            fullData("ui") = allUi
            fullData("messages") = allMessages
            ' Mantiene retrocompatibilità con cached_translations
            fullData("cached_translations") = allUi

            Dim dirName = Path.GetDirectoryName(filePath)
            If Not String.IsNullOrEmpty(dirName) AndAlso Not Directory.Exists(dirName) Then
                Directory.CreateDirectory(dirName)
            End If

            Dim options As New JsonSerializerOptions With {
                .WriteIndented = True
            }
            Dim serialized = JsonSerializer.Serialize(fullData, options)
            Await File.WriteAllTextAsync(filePath, serialized)
        Catch ex As Exception
            Debug.WriteLine($"[TranslationCacheService] Failed to save cache file: {ex.Message}")
        End Try
    End Function

    ''' <summary>
    ''' Traduce un singolo testo restituendo il risultato dettagliato (successo, testo tradotto, messaggio d'errore).
    ''' Rispetta rigorosamente il vincolo di Privacy Opt-In (TODO #69): se il consenso non è concesso, nessun dato lascia il computer.
    ''' </summary>
    Public Async Function TranslateSingleDetailedAsync(text As String, targetLang As String, Optional cancellationToken As CancellationToken = Nothing) As Task(Of TranslationResult)
        If String.IsNullOrEmpty(text) Then Return TranslationResult.Succeeded(text)

        Dim cached As String = Nothing
        If TryGetCachedMessage(text, targetLang, cached) AndAlso Not String.IsNullOrEmpty(cached) Then
            Return TranslationResult.Succeeded(cached)
        End If

        ' Verifica Privacy Opt-in: se non autorizzato, non invia richieste di rete
        If Not PrivacyConsentAccepted Then
            Return TranslationResult.Failed("PRIVACY_CONSENT_REQUIRED", text)
        End If

        Dim provider = ActiveProvider
        Try
            Dim res = Await provider.TranslateSingleAsync(text, targetLang, cancellationToken)
            If res.Success AndAlso Not String.IsNullOrEmpty(res.TranslatedText) AndAlso res.TranslatedText <> text Then
                CacheMessage(text, res.TranslatedText, targetLang)
            End If
            Return res
        Catch ex As Exception
            Debug.WriteLine($"[TranslationCacheService] Translation error via {provider.DisplayName}: {ex.Message}")
            Return TranslationResult.Failed($"Provider unreachable: {ex.Message}", text)
        End Try
    End Function

    ''' <summary>
    ''' Traduce un singolo testo interrogando preventivamente la cache su disco/RAM prima di effettuare chiamate al provider configurato.
    ''' </summary>
    Public Async Function TranslateSingleAsync(text As String, targetLang As String) As Task(Of String)
        Dim res = Await TranslateSingleDetailedAsync(text, targetLang)
        Return If(res.Success AndAlso Not String.IsNullOrEmpty(res.TranslatedText), res.TranslatedText, text)
    End Function

    ''' <summary>
    ''' Translates a list of texts by sending only uncached, non-empty strings to the active provider.
    ''' Enforces Privacy Opt-In (TODO #69) and validates batch part alignment before caching (TASK-0085).
    ''' </summary>
    Public Async Function TranslateBatchDetailedAsync(texts As List(Of String), targetLang As String, Optional cancellationToken As CancellationToken = Nothing) As Task(Of TranslationBatchResult)
        If texts Is Nothing OrElse texts.Count = 0 Then Return TranslationBatchResult.Succeeded(New List(Of String)())

        Dim results As New List(Of String)(New String(texts.Count - 1) {})
        Dim itemSucceeded As New List(Of Boolean)(Enumerable.Repeat(True, texts.Count))
        Dim missingIndices As New List(Of Integer)()
        Dim missingTexts As New List(Of String)()

        For i As Integer = 0 To texts.Count - 1
            Dim t = texts(i)
            If String.IsNullOrWhiteSpace(t) Then
                results(i) = t
                Continue For
            End If

            Dim cached As String = Nothing
            If TryGetCachedMessage(t, targetLang, cached) AndAlso Not String.IsNullOrEmpty(cached) Then
                results(i) = cached
            Else
                itemSucceeded(i) = False
                missingIndices.Add(i)
                missingTexts.Add(t)
            End If
        Next

        ' Return immediately without network calls when every item was empty or already cached.
        If missingTexts.Count = 0 Then
            Return TranslationBatchResult.Succeeded(results, itemSucceeded)
        End If

        ' Enforce Privacy Opt-In before any network transmission.
        If Not PrivacyConsentAccepted Then
            For j As Integer = 0 To missingIndices.Count - 1
                results(missingIndices(j)) = missingTexts(j)
            Next
            Return TranslationBatchResult.Failed("PRIVACY_CONSENT_REQUIRED", results, itemSucceeded)
        End If

        Dim provider = ActiveProvider
        Try
            Dim batchRes = Await provider.TranslateBatchAsync(missingTexts, targetLang, cancellationToken)
            ' Strictly verify batch success and exact count alignment before accepting or caching results (TASK-0085).
            If batchRes IsNot Nothing AndAlso batchRes.Success AndAlso batchRes.Translations IsNot Nothing AndAlso batchRes.Translations.Count = missingTexts.Count Then
                Dim hasItemFlags = (batchRes.ItemSucceeded IsNot Nothing AndAlso batchRes.ItemSucceeded.Count = missingTexts.Count)
                Dim newCacheEntries As New List(Of KeyValuePair(Of String, String))()
                For j As Integer = 0 To missingIndices.Count - 1
                    Dim origIndex = missingIndices(j)
                    Dim origText = missingTexts(j)
                    Dim translatedPart = batchRes.Translations(j)
                    Dim isItemOk = If(hasItemFlags, batchRes.ItemSucceeded(j), True)
                    itemSucceeded(origIndex) = isItemOk

                    If isItemOk AndAlso Not String.IsNullOrEmpty(translatedPart) Then
                        results(origIndex) = translatedPart
                        If translatedPart <> origText Then
                            newCacheEntries.Add(New KeyValuePair(Of String, String)(origText, translatedPart))
                        End If
                    Else
                        ' Never cache failed or empty translations.
                        results(origIndex) = origText
                    End If
                Next

                If newCacheEntries.Count > 0 Then
                    CacheMessagesBatch(newCacheEntries, targetLang)
                End If
                Return TranslationBatchResult.Succeeded(results, itemSucceeded, batchRes.FallbackAttempted)
            Else
                ' Never cache ambiguous or mismatched batch responses; if the provider already ran atomic 1-by-1
                ' fallback and all items failed, propagate failure immediately without redundant retries.
                If batchRes IsNot Nothing AndAlso batchRes.FallbackAttempted Then
                    For j As Integer = 0 To missingIndices.Count - 1
                        results(missingIndices(j)) = missingTexts(j)
                        itemSucceeded(missingIndices(j)) = False
                    Next
                    Return TranslationBatchResult.Failed(If(String.IsNullOrEmpty(batchRes.ErrorMessage), "Batch translation failed", batchRes.ErrorMessage), results, itemSucceeded, True)
                End If

                Debug.WriteLine("[TranslationCacheService] Batch result count mismatch or failure; falling back to atomic 1-by-1 translation.")
                Dim newCacheEntries As New List(Of KeyValuePair(Of String, String))()
                Dim succeededCount As Integer = 0
                Dim lastError As String = If(batchRes IsNot Nothing, batchRes.ErrorMessage, Nothing)

                For j As Integer = 0 To missingIndices.Count - 1
                    If j > 0 Then
                        Await Task.Delay(100, cancellationToken)
                    End If
                    Dim origIndex = missingIndices(j)
                    Dim origText = missingTexts(j)
                    Dim singleRes = Await provider.TranslateSingleAsync(origText, targetLang, cancellationToken)
                    If singleRes IsNot Nothing AndAlso singleRes.Success AndAlso Not String.IsNullOrEmpty(singleRes.TranslatedText) Then
                        results(origIndex) = singleRes.TranslatedText
                        itemSucceeded(origIndex) = True
                        succeededCount += 1
                        If singleRes.TranslatedText <> origText Then
                            newCacheEntries.Add(New KeyValuePair(Of String, String)(origText, singleRes.TranslatedText))
                        End If
                    Else
                        results(origIndex) = origText
                        itemSucceeded(origIndex) = False
                        If singleRes IsNot Nothing AndAlso Not String.IsNullOrEmpty(singleRes.ErrorMessage) Then
                            lastError = singleRes.ErrorMessage
                        End If
                    End If
                Next

                If newCacheEntries.Count > 0 Then
                    CacheMessagesBatch(newCacheEntries, targetLang)
                End If

                If succeededCount = 0 Then
                    Return TranslationBatchResult.Failed(If(String.IsNullOrEmpty(lastError), "Batch translation failed", lastError), results, itemSucceeded, True)
                End If
                Return TranslationBatchResult.Succeeded(results, itemSucceeded, True)
            End If
        Catch ex As Exception
            Debug.WriteLine($"[TranslationCacheService] Batch translation provider error ({provider.DisplayName}): {ex.Message}")
            For j As Integer = 0 To missingIndices.Count - 1
                results(missingIndices(j)) = missingTexts(j)
                itemSucceeded(missingIndices(j)) = False
            Next
            Return TranslationBatchResult.Failed($"Provider error: {ex.Message}", results, itemSucceeded)
        End Try
    End Function

    ''' <summary>
    ''' Translates a list of texts by sending only uncached strings to the active provider.
    ''' </summary>
    Public Async Function TranslateBatchAsync(texts As List(Of String), targetLang As String) As Task(Of List(Of String))
        Dim res = Await TranslateBatchDetailedAsync(texts, targetLang)
        Return res.Translations
    End Function

    Private Async Function TranslateTextHttpAsync(text As String, targetLang As String) As Task(Of String)
        Dim res = Await GoogleTranslationProvider.Instance.TranslateSingleAsync(text, targetLang, CancellationToken.None)
        Return If(res.Success, res.TranslatedText, text)
    End Function
End Class

''' <summary>
''' Gestisce i dizionari di localizzazione dell'interfaccia utente (Inglese e Italiano) e il servizio di traduzione automatica.
''' </summary>
Public Class AppLocalizations
    Private ReadOnly _translations As Dictionary(Of String, String)

    Public Sub New(translations As Dictionary(Of String, String))
        _translations = If(translations, New Dictionary(Of String, String)())
    End Sub

    ''' <summary>Codice della lingua corrente ("en", "it", "fr", "es", "de").</summary>
    Public Property CurrentLanguage As String = "en"

    ''' <summary>
    ''' Crea un'istanza di AppLocalizations per una lingua specifica ("en", "it", "fr", "es", "de").
    ''' </summary>
    Public Shared Function CreateForLanguage(langCode As String) As AppLocalizations
        Dim dict As Dictionary(Of String, String) = Nothing
        Dim lang = If(Not String.IsNullOrWhiteSpace(langCode), langCode.Trim().ToLowerInvariant(), "en")
        Select Case lang
            Case "it"
                dict = ItStrings
            Case "fr"
                dict = FrStrings
            Case "es"
                dict = EsStrings
            Case "de"
                dict = DeStrings
            Case Else
                dict = EnStrings
                lang = "en"
        End Select
        Dim loc As New AppLocalizations(dict) With {.CurrentLanguage = lang}
        Return loc

    End Function

    ''' <summary>
    ''' Restituisce la stringa localizzata per la lingua attualmente attiva nel singleton di localizzazione.
    ''' </summary>
    Public Shared Function GetText(key As String, Optional defaultFallback As String = Nothing) As String
        Dim activeLang = TranslationCacheService.Instance.ActiveLanguage
        Dim locInst = CreateForLanguage(activeLang)
        Dim res = locInst.Get(key)
        If res = key AndAlso Not String.IsNullOrEmpty(defaultFallback) Then
            Return defaultFallback
        End If
        Return res
    End Function


    ''' <summary>Dizionario di localizzazione di fallback per l'interfaccia in lingua Inglese.</summary>
    Public Shared ReadOnly EnStrings As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
        {"settings", "Settings"},
        {"theme", "Theme"},
        {"system", "System"},
        {"light", "Light"},
        {"dark", "Dark"},
        {"match_cohesive", "Match this setting in your chat apps for a cohesive look."},
        {"accent_color", "Accent Color"},
        {"manage_accounts", "Manage Accounts"},
        {"add_account", "Add account"},
        {"always_show_tab_bar", "Always show tab bar"},
        {"updates", "Updates"},
        {"check_updates_launch", "Check for updates on launch"},
        {"check_now", "Check Now"},
        {"devtools", "DevTools"},
        {"debug_active_tab", "Debug active tab"},
        {"delete_account_title", "Delete Account"},
        {"delete_account_confirm", "Delete ""{name}""? This will remove all data for this account."},
        {"delete_account_last", "You cannot delete the last active account."},
        {"cancel", "Cancel"},
        {"delete", "Delete"},
        {"rename", "Rename"},
        {"account_switch_error", "Error switching account: "},
        {"dialog_title_error", "Error"},
        {"language", "Language"},
        {"translate_to_lang", "Translate to {lang}"},
        {"translate_all_messages", "Translate all messages"},
        {"toggle_window", "Toggle Window"},
        {"exit", "Exit"},
        {"translate_message_button", "Translate message button "},
        {"keep_app_in_english", "Keep app UI in English"},
        {"full_page_translation", "Translate entire page"},
        {"show_translate_all_messages_button", "Title bar translate all messages button"},
        {"reload_active_tab", "Reload active tab"},
        {"use_beta_channel", "Use beta update channel"},
        {"notifications", "Notifications"},
        {"show_message_popup", "Show message popup"},
        {"popup_new_message", "New message received"},
        {"popup_unread_messages", "{count} unread messages"},
        {"popup_image_message", "Sent an image"},
        {"settings_cat_general", "General"},
        {"settings_cat_accounts", "Accounts"},
        {"settings_cat_translation", "Translation"},
        {"settings_cat_network", "Network & Tailscale"},
        {"settings_cat_css", "Appearance & CSS"},
        {"settings_cat_storage", "Storage & Performance"},
        {"settings_cat_about", "About & Updates"},
        {"settings_sub_general", "Theme, language, notifications, and spellchecker"},
        {"settings_sub_accounts", "Manage messaging platforms, gateways, and credentials"},
        {"settings_sub_translation", "Translation options and multi-provider AI setup"},
        {"settings_sub_network", "Embedded Tailnet connectivity and local profile staging"},
        {"settings_sub_css", "Custom CSS rules and display presets for web chats"},
        {"settings_sub_storage", "Inactive tab suspension, disk cache limits, and cleanup"},
        {"settings_sub_about", "Version details, update channels, and diagnostics"},
        {"tsnet_section_title", "Embedded Tailscale (tsnet)"},
        {"tsnet_section_desc", "Allows connecting to private Tailnet nodes (*.ts.net or 100.x.y.z) 100% portably without installing Tailscale on Windows."},
        {"tsnet_authkey_label", "AuthKey (optional):"},
        {"tsnet_authkey_tooltip", "tskey-auth-... key for automatic node registration without browser login"},
        {"account_use_tailscale", "Use embedded Tailscale node (tsnet portable)"},
        {"account_insecure_tls", "Bypass SSL/TLS certificate verification (insecure)"},
        {"accounts_count_info", "Configured accounts: {count} of {max}"},
        {"max_accounts_reached", "Maximum limit of {max} accounts reached."},
        {"max_accounts_downgrade_notice", "Downgrade notice: you have {count} active accounts, exceeding the maximum limit of {max}. Existing accounts are preserved and fully functional, but adding new accounts is disabled until you are below the limit."},
        {"accounts_downgrade_blocked", "Cannot add account: you have {count} configured accounts, exceeding the current limit of {max}. Delete one or more accounts or increase the limit to add new accounts."},
        {"max_accounts", "Max accounts:"},
        {"add_whatsapp_account", "Add WhatsApp account"},
        {"add_telegram_account", "Add Telegram account"},
        {"add_openclaw_account", "Add OpenClaw account"},
        {"add_hermes_account", "Add Hermes Agent account"},
        {"add_discord_account", "Add Discord account"},
        {"openclaw_server_url", "Gateway / Tailscale URL:"},
        {"openclaw_auth_token", "Gateway Auth Token:"},
        {"test_connection", "Test Connection"},
        {"connection_testing", "Testing..."},
        {"connection_success", "✓ Online"},
        {"connection_failed", "✗ Unreachable"},
        {"connection_tls_error", "✗ SSL/TLS Certificate Error"},
        {"connection_auth_failed", "⚠ Authentication Failed"},
        {"connection_service_error", "✗ Service Error (HTTP {code})"},
        {"connection_timeout", "✗ Connection Timed Out"},
        {"connection_tooltip_online", "Connected successfully (HTTP {code}) via {endpoint}."},
        {"connection_tooltip_auth_failed", "Authentication rejected (HTTP {code}) at {endpoint}. Check your Auth Token or API Key."},
        {"connection_tooltip_service_error", "Server reachable at {endpoint}, but the service returned HTTP {code}."},
        {"connection_tooltip_timeout", "Connection to {endpoint} timed out after {seconds}s."},
        {"connection_tooltip_unreachable", "Unable to reach {endpoint}: {error}"},
        {"openclaw_insecure_tls", "Bypass SSL/TLS certificate verification (insecure)"},
        {"select_platform", "Select platform"},
        {"about", "About"},
        {"about_title", "About HidaChat"},
        {"app_description", "Portable, lightweight, multi-account desktop client for Windows (WhatsApp, Telegram, OpenClaw, Hermes)."},
        {"author", "Author"},
        {"release_date", "Release Date"},
        {"license", "License"},
        {"runtime_environment", "Environment & Framework"},
        {"portable_directory", "Portable Data Path"},
        {"github_repository", "GitHub Repository"},
        {"report_issue", "Report Issue"},
        {"view_releases", "View Releases"},
        {"bulk_sender", "Excel / CSV Bulk Sender"},
        {"custom_css", "Custom CSS"},
        {"enable_custom_css", "Enable custom CSS rules"},
        {"custom_css_placeholder", "/* Write or paste your custom CSS for WhatsApp and Telegram Web here */"},
        {"apply_css", "Apply CSS"},
        {"css_applied", "CSS applied successfully!"},
        {"css_preset_oled", "OLED Pure Dark"},
        {"css_preset_compact", "Compact Layout"},
        {"css_preset_font", "Modern Font"},
        {"css_preset_reset", "Clear"},
        {"contact_online", "Online"},
        {"contact_typing", "typing..."},
        {"spellchecker", "Spellchecker"},
        {"enable_spellchecker", "Enable native spellchecker in chat inputs"},
        {"spellchecker_language", "Dictionary language"},
        {"spellchecker_lang_auto", "Automatic (follow app language)"},
        {"spellchecker_restart_hint", "Changes will apply when reloading tabs or restarting HidaChat."},
        {"dnd_mode", "Do Not Disturb (Focus Mode)"},
        {"dnd_enable", "Silence all notifications and sounds"},
        {"dnd_duration", "Duration"},
        {"dnd_30m", "For 30 minutes"},
        {"dnd_1h", "For 1 hour"},
        {"dnd_2h", "For 2 hours"},
        {"dnd_8h", "For 8 hours"},
        {"dnd_indefinite", "Until turned off"},
        {"dnd_active_until", "Do Not Disturb active until {time}"},
        {"dnd_active_indefinite", "Do Not Disturb active (indefinite)"},
        {"privacy_mode", "Privacy Mode (Blur Shield)"},
        {"privacy_mode_enable_tooltip", "Enable Privacy Mode / Blur Shield (Alt+P)"},
        {"privacy_mode_disable_tooltip", "Privacy Mode active — Click or press Alt+P to disable"},
        {"app_lock_section", "Security & App Lock"},
        {"app_lock_enable", "Enable Application Lock (PIN / Master Password)"},
        {"app_lock_hint", "Protect HidaChat with a PIN or master password on startup, after inactivity, or instantly with Ctrl+L."},
        {"app_lock_on_startup", "Lock automatically on startup"},
        {"app_lock_idle_timeout", "Auto-lock after inactivity:"},
        {"app_lock_idle_never", "Never (manual only)"},
        {"app_lock_idle_5m", "5 minutes"},
        {"app_lock_idle_15m", "15 minutes"},
        {"app_lock_idle_30m", "30 minutes"},
        {"app_lock_idle_60m", "60 minutes"},
        {"app_lock_current_pin", "Current PIN / Password"},
        {"app_lock_new_pin", "New PIN / Password (min. 4 characters)"},
        {"app_lock_confirm_pin", "Confirm PIN / Password"},
        {"app_lock_save_pin_btn", "Save PIN / Password"},
        {"app_lock_update_pin_btn", "Update PIN / Password"},
        {"app_lock_lock_now_btn", "Lock Now (Ctrl+L)"},
        {"app_lock_status_disabled", "Disabled"},
        {"app_lock_status_active", "Active"},
        {"app_lock_status_pin_required", "PIN required"},
        {"app_lock_enter_current_to_disable", "Enter your current PIN / password to disable App Lock."},
        {"app_lock_wrong_current_pin", "Current PIN / password is incorrect."},
        {"app_lock_pin_too_short", "PIN / password must be at least 4 characters."},
        {"app_lock_pin_mismatch", "PIN / password confirmation does not match."},
        {"app_lock_pin_saved", "PIN / password saved. Application Lock is now active."},
        {"app_lock_disabled_toast", "Application Lock disabled."},
        {"app_lock_tooltip", "Lock Application (Ctrl+L)"},
        {"app_lock_overlay_title", "HidaChat is Locked"},
        {"app_lock_overlay_subtitle", "Enter your PIN or master password to unlock."},
        {"app_lock_unlock_btn", "Unlock"},
        {"app_lock_wrong_pin", "Incorrect PIN or master password."},
        {"app_lock_cooldown_msg", "Too many failed attempts. Try again in {seconds}s."},
        {"update_insufficient_permissions", "Cannot update automatically." & vbCrLf & "The application lacks write permissions in the installation directory." & vbCrLf & vbCrLf & "Please move the application to a writable user-owned folder (e.g. Documents, Desktop, or a USB drive)." & vbCrLf & "Avoid protected system paths such as C:\Program Files / C:\Programmi." & vbCrLf & vbCrLf & "Available version: v{version}"},
        {"update_insufficient_permissions_title", "Insufficient Permissions"},
        {"update_missing_checksum", "Cannot verify update integrity." & vbCrLf & vbCrLf & "No valid SHA-256 cryptographic checksum was provided with this version on GitHub." & vbCrLf & vbCrLf & "The update has been aborted for security reasons."},
        {"update_integrity_failed_title", "Update Integrity Error"},
        {"update_checksum_mismatch", "Update integrity check failed!" & vbCrLf & vbCrLf & "The SHA-256 cryptographic hash of the downloaded update file does not match the expected hash:" & vbCrLf & vbCrLf & "Computed: {computed}" & vbCrLf & "Expected: {expected}" & vbCrLf & vbCrLf & "The update has been aborted to ensure system safety."},
        {"update_download_error", "Update download failed or timed out:" & vbCrLf & vbCrLf & "{error}"},
        {"update_download_error_title", "Update Download Error"},
        {"update_signature_invalid", "Digital signature verification failed on the update executable." & vbCrLf & vbCrLf & "The update has been aborted for security reasons."},
        {"update_already_latest", "You already have the latest version (v{version})!"},
        {"update_already_latest_title", "Up to Date"},
        {"update_no_new_version", "The remote version (v{remote}) is older than or equal to current version (v{current})."},
        {"update_no_new_version_title", "Update"},
        {"update_available_prompt", "A new version of HidaChat (v{version}) is available!" & vbCrLf & vbCrLf & "Would you like to download and install the update now?"},
        {"update_available_title", "Update Available"},
        {"update_install_error", "An error occurred while installing the update:" & vbCrLf & vbCrLf & "{error}"},
        {"update_install_error_title", "Update Error"},
        {"update_check_failed", "Failed to check for updates:" & vbCrLf & vbCrLf & "{error}"},
        {"update_check_failed_network", "Unable to check for updates. Please check your internet connection or try again later."},
        {"update_check_failed_network_detail", "Unable to check for updates. Please check your internet connection or try again later." & vbCrLf & vbCrLf & "Details: {error}"},
        {"update_check_timeout", "The update check request timed out. Please check your internet connection and try again later."},
        {"update_check_rate_limited", "GitHub API rate limit exceeded (HTTP {code}). Unauthenticated update checks are limited to 60 requests per hour. Please try again later."},
        {"update_check_rate_limited_reset", "GitHub API rate limit exceeded (HTTP {code}). Unauthenticated update checks are limited to 60 requests per hour. Please try again after {resetTime}."},
        {"update_check_http_404", "No published release was found on GitHub for the selected update channel (HTTP 404)."},
        {"update_check_http_error", "GitHub returned an HTTP error while checking for updates: HTTP {code} ({reason})."},
        {"update_check_failed_title", "Update Check"},
        {"update_no_asset", "No update package is attached to the remote release."},
        {"update_dialog_title", "HidaChat Update"},
        {"update_already_in_progress", "An update is already in progress for this installation. Please wait for it to finish."},
        {"update_stage_downloading", "Downloading update package ({version})..."},
        {"update_stage_download_progress", "Downloaded {downloadedMb} MB of {totalMb} MB ({percent}%)"},
        {"update_stage_verifying", "Verifying SHA-256 integrity and digital signature..."},
        {"update_stage_extracting", "Extracting update files..."},
        {"update_stage_closing", "Closing HidaChat and preparing file replacement..."},
        {"update_stage_copying", "Applying update and updating application files..."},
        {"update_stage_restarting", "Update completed. Restarting HidaChat..."},
        {"update_stage_backup", "Creating safety backup of installation binaries..."},
        {"update_stage_rollback", "Restoring previous version from backup..."},
        {"update_rollback_success", "An error occurred while applying the update. The previous version of HidaChat was restored successfully:" & vbCrLf & vbCrLf & "{error}"},
        {"update_launcher_failed_title", "Updater Launch Failed"},
        {"update_launcher_failed_prompt", "Failed to launch the updater process or fallback script (for example, blocked by antivirus, security policy, or missing file):" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "HidaChat has already closed active sessions to prepare for the update and must close now." & vbCrLf & vbCrLf & "Would you like to restart HidaChat now?"},
        {"update_restart_failed", "Unable to restart HidaChat automatically:" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "Please start HidaChat manually."},
        {"settings_corrupt_recovery_title", "Settings Recovery"},
        {"settings_corrupt_recovered_msg", "The 'settings.json' configuration file was corrupted and has been archived as '{file}'." & vbCrLf & vbCrLf & "Settings and accounts have been successfully restored from the last available backup (.bak)."},
        {"settings_corrupt_reset_title", "Configuration Error"},
        {"accounts_corrupt_title", "Account Configuration Error"},
        {"accounts_corrupt_msg", "The accounts configuration in 'settings.json' is corrupted or invalid and could not be loaded." & vbCrLf & vbCrLf & "A safety backup has been created as '{file}'." & vbCrLf & vbCrLf & "To protect existing profiles and login sessions, automatic saving and profile cleanup have been disabled. Please restore or correct the file manually."},
        {"settings_corrupt_reset_msg", "The 'settings.json' configuration file was corrupted and has been archived as '{file}'." & vbCrLf & vbCrLf & "A valid backup could not be recovered: the application has started with default settings."},
        {"network_drive_warning_title", "Network Drive Warning"},
        {"network_drive_warning_msg", "HidaChat is running from a network drive ({path})." & vbCrLf & vbCrLf & "Warning: Microsoft WebView2 does not support storing browser profiles on network drives or SMB shares. This frequently causes WhatsApp Web to lose its session or disconnect on restart." & vbCrLf & vbCrLf & "It is strongly recommended to run HidaChat from a local drive (e.g. C:\HidaChat)."},
        {"network_drive_staging_info", "HidaChat is running from a network drive ({path})." & vbCrLf & vbCrLf & "Local Session Staging is ACTIVE: your chat sessions and login data are handled on local disk and synchronized to the network share on exit to prevent WebView2 session loss."},
        {"network_drive_section", "Network Drives"},
        {"enable_network_profile_staging", "Enable local staging for network drives"},
        {"enable_network_profile_staging_hint", "Improves session stability and prevents WhatsApp disconnection when running from network shares (SMB/UNC)."},
        {"network_drive_session_conflict", "Warning: Account '{name}' appears to be active on another computer ({machine}). Simultaneous usage may cause disconnects."},
        {"secret_decrypt_error_title", "Credential Decryption Warning"},
        {"secret_decrypt_error_msg", "Could not decrypt the stored Tailscale AuthKey: the application folder was opened on a different computer or Windows user profile (DPAPI protection is machine/user-bound)." & vbCrLf & vbCrLf & "To re-enable Tailscale integration, please re-enter the AuthKey in Settings."},
        {"folder_locked_title", "Application Folder in Use"},
        {"folder_locked_msg", "The HidaChat folder is currently locked and in use by another instance or computer:" & vbCrLf & vbCrLf & "• Machine: {machine}" & vbCrLf & "• User: {user}" & vbCrLf & "• PID: {pid}" & vbCrLf & "• Started at: {time}" & vbCrLf & vbCrLf & "To prevent WebView2 profile and session data corruption, running multiple concurrent instances from the same folder is not allowed."},
        {"close", "Close"},
        {"tab_hibernation_section", "Tab Hibernation"},
        {"enable_tab_hibernation", "Enable inactive tab hibernation"},
        {"enable_tab_hibernation_hint", "Reduces RAM usage by suspending background tabs when idle. They resume instantly when selected."},
        {"tab_hibernation_timeout", "Inactivity timeout:"},
        {"cache_section", "Cache & Storage"},
        {"disk_cache_limit", "Chromium disk cache limit:"},
        {"disk_cache_limit_hint", "Limits disk space used by Chromium HTTP cache per profile (applied upon tab reload)."},
        {"optimize_storage_btn", "Optimize Space (Live Compact)"},
        {"optimize_storage_hint", "Performs surgical live cache compaction (HTTP disk cache and Service Worker CacheStorage) without logging out accounts."},
        {"optimize_storage_success_title", "Space Optimized"},
        {"optimize_storage_success_msg", "Live cache compaction completed successfully! Cache storage and disk cache compacted without touching login credentials."},
        {"smart_clean_cache_btn", "Clean Cache (keep login)"},
        {"smart_clean_cache_hint", "Deletes temporary files, HTTP cache, shaders and GPU cache without logging out (cookies, sessions and IndexedDB remain intact)."},
        {"smart_clean_cache_confirm_title", "Clean Cache"},
        {"smart_clean_cache_confirm_msg", "Do you want to clean temporary files and browser caches for all accounts? Login sessions and credentials will be preserved."},
        {"smart_clean_cache_success_title", "Cache Cleaned"},
        {"smart_clean_cache_success_msg", "Cache cleanup completed successfully! Account sessions and logins were preserved."},
        {"account_clean_cache", "Clean account cache"},
        {"account_mute_tab", "Mute tab audio"},
        {"account_unmute_tab", "Unmute tab audio"},
        {"account_copy_link", "Copy chat link / URL"},
        {"chat_link_copied", "Link copied to clipboard!"},
        {"media_playing_tooltip", "Playing audio (click to mute)"},
        {"media_muted_tooltip", "Audio muted (click to unmute)"},
        {"mute_active_tab_tooltip", "Mute/Unmute active tab audio (Ctrl+M)"},
        {"copy_chat_link_tooltip", "Copy active chat link / URL"},
        {"hibernated_badge_tooltip", "Tab hibernated (auto-resumes on click)"},
        {"account_repair_tab", "Repair tab (reset corrupted database)"},
        {"account_move_left", "Move left"},
        {"account_move_right", "Move right"},
        {"account_move_up", "Move up"},
        {"account_move_down", "Move down"},
        {"account_repair_confirm_title", "Repair Tab"},
        {"account_repair_confirm_msg", "This will repair the tab's local database and service worker cache, then reload the page to fix white screens and data corruption. Continue?"},
        {"account_repair_success_title", "Repair Completed"},
        {"account_repair_success_msg", "The tab's storage has been repaired and the page has been reloaded."},
        {"shutdown_dialog_title", "Closing HidaChat"},
        {"shutdown_dialog_header", "Saving data and closing..."},
        {"shutdown_stage_settings", "Saving settings and account preferences..."},
        {"shutdown_stage_webviews", "Gracefully terminating web browser processes..."},
        {"shutdown_stage_network_sync", "Synchronizing profiles and chat sessions to network share..."},
        {"shutdown_stage_tsnet", "Stopping network proxy and releasing lock leases..."},
        {"shutdown_stage_complete", "Finalizing and closing..."},
        {"tailscale_dialog_title", "Tailscale Connection Status"},
        {"tailscale_dialog_header", "Unable to load {platform}: {name}"},
        {"tailscale_error_tsnet_needs_login", "The embedded Tailscale node requires authentication. Please log in to connect to your Tailnet and access the service."},
        {"tailscale_error_tsnet_stopped", "The embedded Tailscale service (tsnet) is not running or failed to initialize."},
        {"tailscale_error_node_unreachable", "Tailscale connection is active, but the remote host '{host}' is unreachable or offline. Please check that the remote device is powered on and connected to your Tailnet."},
        {"tailscale_error_client_disconnected", "The Tailscale client is not running or disconnected on this computer. Please launch and connect Tailscale, then try again."},
        {"tailscale_error_generic_failure", "Unable to reach the server '{host}'. A network or connection timeout error occurred."},
        {"tailscale_error_tls_failure", "The remote host '{host}' presented an untrusted, expired, or invalid SSL/TLS certificate. Standard HTTPS certificate verification prevented an insecure connection."},
        {"tailscale_btn_retry", "Retry"},
        {"tailscale_btn_login", "Log in to Tailscale"},
        {"tailscale_btn_settings", "Open Settings"},
        {"tailscale_btn_close", "Close"},
        {"agent_offline_banner_title", "Agent Offline / Unreachable"},
        {"agent_offline_banner_detail", "Tailscale is connected, but the {platform} service is not responding at the configured server URL ({url})."},
        {"agent_offline_banner_detail_generic", "Unable to reach {platform} at the configured server URL ({url}). Check the connection or Tailscale status and try again."},
        {"agent_offline_banner_btn_retry", "Retry Connection"},
        {"agent_offline_banner_btn_settings", "Account Settings"},
        {"agent_offline_banner_status_label", "Configured URL"},
        {"agent_offline_banner_hint", "Automatic connection popups are paused for this tab. Press Retry Connection or Reload (F5 / Ctrl+R) to check again."},
        {"storage_recovery_dialog_title", "Storage Integrity Recovery"},
        {"storage_recovery_dialog_header", "Repairing local storage and database..."},
        {"storage_recovery_stage_checking", "Checking IndexedDB and storage integrity for {account}..."},
        {"storage_recovery_stage_detected", "Storage corruption detected for {account}. Rebuilding database..."},
        {"storage_recovery_stage_repairing", "Purging corrupted IndexedDB/ServiceWorker caches (preserving logins)..."},
        {"storage_recovery_stage_reloading", "Reloading web view and mounting clean database..."},
        {"storage_recovery_stage_completed", "Storage recovery completed successfully!"},
        {"whatsapp_storage_recovery_confirm_title", "WhatsApp Storage Issue Detected"},
        {"whatsapp_storage_recovery_confirm_msg", "HidaChat detected a local database error for '{account}' ({platform})." & vbCrLf & vbCrLf & "Resetting IndexedDB will clear local WhatsApp session keys and require scanning the QR code again." & vbCrLf & vbCrLf & "Do you want to reset the local database now? Choose No to keep your current session data intact."},
        {"shutdown_block_reason", "Closing chat sessions and saving local databases..."},
        {"shutdown_stage_saving_account", "Saving {account} to network folder..."},
        {"shutdown_stage_network_retry", "Network interrupted ({account}) — data cached locally, retrying in 1s (#{attempt})..."},
        {"shutdown_cancel_network_wait", "Keep in local cache & exit"},
        {"share_whatsapp_across_pcs_label", "Share WhatsApp session across PCs (Portable Roaming)"},
        {"share_whatsapp_across_pcs_hint", "One WhatsApp login works across all PCs using this network folder. Automatically cleans machine-specific cookies on PC switch and saves WhatsApp first on exit."},
        {"translation_privacy_title", "Translation & Privacy Notice"},
        {"translation_privacy_header", "Authorize Message Translation"},
        {"translation_privacy_body", "To translate chat messages not yet cached locally, their text will be sent to the configured translation provider ({provider})." & vbLf & vbLf & "Cloud providers (e.g. Google Translate) transmit message content to remote servers. You can also configure a local or self-hosted provider (LibreTranslate, Ollama, LM Studio) in Settings to keep all data on your machine." & vbLf & vbLf & "Do you want to authorize message translations?"},
        {"translation_privacy_allow", "Allow & Enable"},
        {"translation_privacy_settings", "Configure Provider..."},
        {"translation_consent_declined", "Translation cancelled: privacy consent required"},
        {"translation_provider", "Translation Provider"},
        {"translation_privacy_consent_checkbox", "I consent to sending message text to the selected translation provider"},
        {"translation_url", "Endpoint URL:"},
        {"translation_model", "Model Name:"},
        {"translation_api_key", "API Key (optional):"},
        {"translation_test_btn", "Test Connection"},
        {"translation_test_success", "✓ Connected successfully ({latency} ms)"},
        {"translation_test_failure", "✗ Connection failed: {error}"},
        {"translation_provider_unreachable", "Translation failed: Provider unreachable"},
        {"translation_rate_limit_hint", "Rate limit reached. Wait a few minutes or switch provider."},
        {"bulk_err_phone_missing", "Phone number missing"},
        {"bulk_err_phone_invalid", "Invalid phone number"},
        {"bulk_err_recipient_missing", "No username or phone number specified"},
        {"bulk_err_draft_detected", "Pre-existing draft detected in chat input: sending aborted to prevent sending wrong text"},
        {"bulk_err_send_rejected", "Send action ignored or not accepted by client: sending unconfirmed"},
        {"bulk_err_send_timeout", "Timeout waiting for client send confirmation"},
        {"bulk_err_number_not_registered", "Phone number not registered on WhatsApp"},
        {"bulk_err_user_not_found", "User or phone number not found on Telegram"},
        {"bulk_status_stopping", "Stopping in progress..."},
        {"bulk_status_cancelled", "Sending cancelled by user."},
        {"bulk_status_interrupted", "Interrupted"},
        {"bulk_title_cancelled", "Sending Cancelled"},
        {"bulk_status_completed", "Completed"},
        {"bulk_status_failed", "Error during sending: {0}"},
        {"bulk_csv_delimiter_label", "CSV separator:"},
        {"bulk_csv_delimiter_auto", "Auto-detect"},
        {"bulk_csv_delimiter_comma", "Comma (,)"},
        {"bulk_csv_delimiter_semicolon", "Semicolon (;)"},
        {"bulk_csv_delimiter_tab", "Tab (\t)"},
        {"bulk_csv_ambiguous_title", "Select CSV Separator"},
        {"bulk_csv_ambiguous_message", "The CSV separator in '{file}' is ambiguous. Please select which separator should be used to parse the columns:"},
        {"bulk_csv_candidate_columns", "{cols} columns detected"},
        {"bulk_csv_preview_label", "Column preview (first row):"}
    }


    ''' <summary>Dizionario di localizzazione nativa per l'interfaccia in lingua Italiana.</summary>
    Public Shared ReadOnly ItStrings As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
        {"settings", "Impostazioni"},
        {"theme", "Tema"},
        {"system", "Sistema"},
        {"light", "Chiaro"},
        {"dark", "Scuro"},
        {"match_cohesive", "Abbina questa impostazione nelle tue app per un aspetto coerente."},
        {"accent_color", "Colore in evidenza"},
        {"manage_accounts", "Gestione Account"},
        {"add_account", "Aggiungi account"},
        {"add_whatsapp_account", "Aggiungi account WhatsApp"},
        {"add_telegram_account", "Aggiungi account Telegram"},
        {"add_openclaw_account", "Aggiungi account OpenClaw"},
        {"add_hermes_account", "Aggiungi account Hermes Agent"},
        {"add_discord_account", "Aggiungi account Discord"},
        {"openclaw_server_url", "URL Gateway / Tailscale:"},
        {"openclaw_auth_token", "Token di Autenticazione Gateway:"},
        {"test_connection", "Verifica Connessione"},
        {"connection_testing", "Verifica in corso..."},
        {"connection_success", "✓ In linea"},
        {"connection_failed", "✗ Non raggiungibile"},
        {"connection_tls_error", "✗ Errore certificato SSL/TLS"},
        {"connection_auth_failed", "⚠ Autenticazione fallita"},
        {"connection_service_error", "✗ Errore servizio (HTTP {code})"},
        {"connection_timeout", "✗ Timeout connessione"},
        {"connection_tooltip_online", "Connessione riuscita (HTTP {code}) su {endpoint}."},
        {"connection_tooltip_auth_failed", "Autenticazione rifiutata (HTTP {code}) su {endpoint}. Verifica il Token di autenticazione o la API Key."},
        {"connection_tooltip_service_error", "Server raggiungibile su {endpoint}, ma il servizio ha restituito HTTP {code}."},
        {"connection_tooltip_timeout", "Connessione a {endpoint} scaduta dopo {seconds}s."},
        {"connection_tooltip_unreachable", "Impossibile raggiungere {endpoint}: {error}"},
        {"openclaw_insecure_tls", "Ignora verifica certificato SSL/TLS (non sicuro)"},
        {"select_platform", "Seleziona piattaforma"},
        {"always_show_tab_bar", "Mostra sempre la barra delle schede"},
        {"updates", "Aggiornamenti"},
        {"check_updates_launch", "Controlla aggiornamenti all'avvio"},
        {"check_now", "Controlla Ora"},
        {"devtools", "Strumenti di sviluppo"},
        {"debug_active_tab", "Debug scheda attiva"},
        {"delete_account_title", "Elimina Account"},
        {"delete_account_confirm", "Eliminare ""{name}""? Tutti i dati di questo account verranno rimossi."},
        {"delete_account_last", "Non è possibile eliminare l'unico account attivo."},
        {"cancel", "Annulla"},
        {"delete", "Elimina"},
        {"rename", "Rinomina"},
        {"account_switch_error", "Errore nel cambio account: "},
        {"dialog_title_error", "Errore"},
        {"language", "Lingua"},
        {"translate_to_lang", "Traduci in {lang}"},
        {"translate_all_messages", "Traduci tutti i messaggi"},
        {"toggle_window", "Mostra / Nascondi finestra"},
        {"exit", "Esci"},
        {"translate_message_button", "Pulsante traduci messaggio"},
        {"keep_app_in_english", "Mantieni interfaccia in inglese"},
        {"full_page_translation", "Traduci l'intera pagina"},
        {"show_translate_all_messages_button", "Pulsante traduci tutto nella barra del titolo"},
        {"reload_active_tab", "Ricarica scheda attiva"},
        {"use_beta_channel", "Usa canale di aggiornamento beta"},
        {"notifications", "Notifiche"},
        {"show_message_popup", "Mostra popup messaggio"},
        {"popup_new_message", "Nuovo messaggio ricevuto"},
        {"popup_unread_messages", "{count} messaggi non letti"},
        {"popup_image_message", "Ha inviato un'immagine"},
        {"settings_cat_general", "Generale"},
        {"settings_cat_accounts", "Account"},
        {"settings_cat_translation", "Traduzioni"},
        {"settings_cat_network", "Rete & Tailscale"},
        {"settings_cat_css", "Aspetto & CSS"},
        {"settings_cat_storage", "Spazio & Prestazioni"},
        {"settings_cat_about", "Info & Aggiornamenti"},
        {"settings_sub_general", "Tema, lingua, notifiche e correttore ortografico"},
        {"settings_sub_accounts", "Gestisci piattaforme di messaggistica, gateway e credenziali"},
        {"settings_sub_translation", "Opzioni di traduzione e configurazione provider AI"},
        {"settings_sub_network", "Connettività Tailnet integrata e staging profili su disco locale"},
        {"settings_sub_css", "Regole CSS personalizzate e preset grafici per le chat web"},
        {"settings_sub_storage", "Sospensione schede inattive, limiti cache disco e pulizia"},
        {"settings_sub_about", "Dettagli versione, canali di aggiornamento e diagnostica"},
        {"tsnet_section_title", "Tailscale Integrato (tsnet)"},
        {"tsnet_section_desc", "Consente di raggiungere host sulla tua Tailnet privata (*.ts.net o 100.x.y.z) in modalità 100% portatile senza installare Tailscale."},
        {"tsnet_authkey_label", "AuthKey (opzionale):"},
        {"tsnet_authkey_tooltip", "Chiave tskey-auth-... per registrazione automatica del nodo senza login browser"},
        {"account_use_tailscale", "Usa nodo Tailscale integrato (tsnet portatile)"},
        {"account_insecure_tls", "Ignora verifica certificato SSL/TLS (non sicuro)"},
        {"accounts_count_info", "Account configurati: {count} su {max}"},
        {"max_accounts_reached", "Raggiunto il limite massimo di {max} account."},
        {"max_accounts_downgrade_notice", "Avviso di downgrade: sono presenti {count} account attivi rispetto al limite massimo di {max}. Gli account esistenti restano attivi e funzionanti, ma non sarà possibile aggiungerne di nuovi finché non si rientra nel limite."},
        {"accounts_downgrade_blocked", "Impossibile aggiungere un account: sono presenti {count} account rispetto al limite massimo impostato di {max}. Rimuovi uno o più account o aumenta il limite per poterne aggiungere altri."},
        {"max_accounts", "Max account:"},
        {"about", "Informazioni"},
        {"about_title", "Informazioni su HidaChat"},
        {"app_description", "Client desktop Windows portatile, leggero e multi-account (WhatsApp, Telegram, OpenClaw, Hermes)."},
        {"author", "Autore"},
        {"release_date", "Data di rilascio"},
        {"license", "Licenza"},
        {"runtime_environment", "Ambiente e Framework"},
        {"portable_directory", "Percorso Dati Portatile"},
        {"github_repository", "Repository GitHub"},
        {"report_issue", "Segnala Problema"},
        {"view_releases", "Visualizza Release"},
        {"bulk_sender", "Invio Massivo Excel / CSV"},
        {"custom_css", "CSS Personalizzato"},
        {"enable_custom_css", "Abilita regole CSS personalizzate"},
        {"custom_css_placeholder", "/* Inserisci qui il tuo CSS personalizzato per WhatsApp e Telegram Web */"},
        {"apply_css", "Applica CSS"},
        {"css_applied", "CSS applicato con successo!"},
        {"css_preset_oled", "OLED Nero Puro"},
        {"css_preset_compact", "Layout Compatto"},
        {"css_preset_font", "Font Moderno"},
        {"css_preset_reset", "Ripristina"},
        {"contact_online", "Online"},
        {"contact_typing", "sta scrivendo..."},
        {"spellchecker", "Controllo Ortografico"},
        {"enable_spellchecker", "Abilita correttore ortografico nei campi di testo"},
        {"spellchecker_language", "Lingua del dizionario"},
        {"spellchecker_lang_auto", "Automatica (segue la lingua dell'app)"},
        {"spellchecker_restart_hint", "Le modifiche avranno effetto ricaricando le schede o riavviando HidaChat."},
        {"dnd_mode", "Non Disturbare (Focus Mode)"},
        {"dnd_enable", "Disattiva tutte le notifiche e i suoni"},
        {"dnd_duration", "Durata"},
        {"dnd_30m", "Per 30 minuti"},
        {"dnd_1h", "Per 1 ora"},
        {"dnd_2h", "Per 2 ore"},
        {"dnd_8h", "Per 8 ore"},
        {"dnd_indefinite", "Fino a disattivazione"},
        {"dnd_active_until", "Non Disturbare attivo fino alle {time}"},
        {"dnd_active_indefinite", "Non Disturbare attivo (indefinito)"},
        {"privacy_mode", "Modalità Privacy (Sfocatura)"},
        {"privacy_mode_enable_tooltip", "Attiva Modalità Privacy / Sfocatura (Alt+P)"},
        {"privacy_mode_disable_tooltip", "Modalità Privacy attiva — Clicca o premi Alt+P per disattivare"},
        {"app_lock_section", "Sicurezza e Blocco App"},
        {"app_lock_enable", "Abilita Blocco Applicazione (PIN / Master Password)"},
        {"app_lock_hint", "Proteggi HidaChat con un PIN o master password all'avvio, dopo inattività o istantaneamente con Ctrl+L."},
        {"app_lock_on_startup", "Blocca automaticamente all'avvio"},
        {"app_lock_idle_timeout", "Blocco automatico dopo inattività:"},
        {"app_lock_idle_never", "Mai (solo manuale)"},
        {"app_lock_idle_5m", "5 minuti"},
        {"app_lock_idle_15m", "15 minuti"},
        {"app_lock_idle_30m", "30 minuti"},
        {"app_lock_idle_60m", "60 minuti"},
        {"app_lock_current_pin", "PIN / Password attuale"},
        {"app_lock_new_pin", "Nuovo PIN / Password (min. 4 caratteri)"},
        {"app_lock_confirm_pin", "Conferma PIN / Password"},
        {"app_lock_save_pin_btn", "Salva PIN / Password"},
        {"app_lock_update_pin_btn", "Aggiorna PIN / Password"},
        {"app_lock_lock_now_btn", "Blocca ora (Ctrl+L)"},
        {"app_lock_status_disabled", "Disabilitato"},
        {"app_lock_status_active", "Attivo"},
        {"app_lock_status_pin_required", "PIN richiesto"},
        {"app_lock_enter_current_to_disable", "Inserisci il PIN / password attuale per disabilitare il Blocco App."},
        {"app_lock_wrong_current_pin", "Il PIN / password attuale non è corretto."},
        {"app_lock_pin_too_short", "Il PIN / password deve contenere almeno 4 caratteri."},
        {"app_lock_pin_mismatch", "La conferma del PIN / password non coincide."},
        {"app_lock_pin_saved", "PIN / password salvato. Il Blocco Applicazione è ora attivo."},
        {"app_lock_disabled_toast", "Blocco Applicazione disabilitato."},
        {"app_lock_tooltip", "Blocca Applicazione (Ctrl+L)"},
        {"app_lock_overlay_title", "HidaChat è bloccato"},
        {"app_lock_overlay_subtitle", "Inserisci il PIN o la master password per sbloccare."},
        {"app_lock_unlock_btn", "Sblocca"},
        {"app_lock_wrong_pin", "PIN o master password non corretti."},
        {"app_lock_cooldown_msg", "Troppi tentativi falliti. Riprova tra {seconds}s."},
        {"update_insufficient_permissions", "Impossibile aggiornare automaticamente." & vbCrLf & "L'applicazione non dispone dei permessi di scrittura nella cartella di installazione." & vbCrLf & vbCrLf & "Sposta l'applicazione in una cartella scrivibile dall'utente (es. Documenti, Desktop o unità USB)." & vbCrLf & "Evita percorsi di sistema protetti come C:\Programmi (C:\Program Files)." & vbCrLf & vbCrLf & "Versione disponibile: v{version}"},
        {"update_insufficient_permissions_title", "Permessi Insufficienti"},
        {"update_missing_checksum", "Impossibile verificare l'integrità dell'aggiornamento." & vbCrLf & vbCrLf & "Nessun checksum crittografico SHA-256 valido è stato fornito con questa versione su GitHub." & vbCrLf & vbCrLf & "L'aggiornamento è stato interrotto per garantire la sicurezza del sistema."},
        {"update_integrity_failed_title", "Errore Integrità Aggiornamento"},
        {"update_checksum_mismatch", "Verifica di integrità fallita!" & vbCrLf & vbCrLf & "L'impronta crittografica SHA-256 del file di aggiornamento scaricato non corrisponde a quella attesa:" & vbCrLf & vbCrLf & "Hash calcolato: {computed}" & vbCrLf & "Hash atteso:    {expected}" & vbCrLf & vbCrLf & "L'aggiornamento è stato interrotto per garantire la sicurezza del sistema."},
        {"update_download_error", "Download dell'aggiornamento non riuscito o timeout superato:" & vbCrLf & vbCrLf & "{error}"},
        {"update_download_error_title", "Errore Download Aggiornamento"},
        {"update_signature_invalid", "Verifica della firma digitale fallita sull'eseguibile di aggiornamento." & vbCrLf & vbCrLf & "L'installazione è stata interrotta per garantire la sicurezza del sistema."},
        {"update_already_latest", "Hai già la versione più recente (v{version})!"},
        {"update_already_latest_title", "Aggiornato"},
        {"update_no_new_version", "La versione remota (v{remote}) è precedente o uguale a quella corrente (v{current})."},
        {"update_no_new_version_title", "Aggiornamento"},
        {"update_available_prompt", "È disponibile una nuova versione di HidaChat (v{version})!" & vbCrLf & vbCrLf & "Desideri scaricare ed installare l'aggiornamento ora?"},
        {"update_available_title", "Aggiornamento Disponibile"},
        {"update_install_error", "Errore durante l'installazione dell'aggiornamento:" & vbCrLf & vbCrLf & "{error}"},
        {"update_install_error_title", "Errore Aggiornamento"},
        {"update_check_failed", "Errore durante la verifica degli aggiornamenti:" & vbCrLf & vbCrLf & "{error}"},
        {"update_check_failed_network", "Impossibile verificare la presenza di aggiornamenti. Verifica la connessione Internet o riprova più tardi."},
        {"update_check_failed_network_detail", "Impossibile verificare la presenza di aggiornamenti. Verifica la connessione Internet o riprova più tardi." & vbCrLf & vbCrLf & "Dettagli: {error}"},
        {"update_check_timeout", "La richiesta di verifica aggiornamenti è scaduta (timeout). Verifica la connessione Internet e riprova più tardi."},
        {"update_check_rate_limited", "Limite di richieste alle API GitHub superato (HTTP {code}). I controlli non autenticati sono limitati a 60 richieste all'ora. Riprova più tardi."},
        {"update_check_rate_limited_reset", "Limite di richieste alle API GitHub superato (HTTP {code}). I controlli non autenticati sono limitati a 60 richieste all'ora. Riprova dopo le {resetTime}."},
        {"update_check_http_404", "Nessuna release pubblicata trovata su GitHub per il canale di aggiornamento selezionato (HTTP 404)."},
        {"update_check_http_error", "GitHub ha restituito un errore HTTP durante la verifica degli aggiornamenti: HTTP {code} ({reason})."},
        {"update_check_failed_title", "Verifica Aggiornamenti"},
        {"update_no_asset", "Nessun pacchetto di aggiornamento valido allegato alla versione remota."},
        {"update_dialog_title", "Aggiornamento HidaChat"},
        {"update_already_in_progress", "È già in corso un aggiornamento per questa installazione. Attendi il completamento."},
        {"update_stage_downloading", "Scaricamento del pacchetto di aggiornamento ({version})..."},
        {"update_stage_download_progress", "Scaricati {downloadedMb} MB di {totalMb} MB ({percent}%)"},
        {"update_stage_verifying", "Verifica integrità crittografica SHA-256 e firma digitale..."},
        {"update_stage_extracting", "Estrazione dei file di aggiornamento..."},
        {"update_stage_closing", "Chiusura di HidaChat e preparazione sostituzione file..."},
        {"update_stage_copying", "Applicazione aggiornamento e sostituzione file..."},
        {"update_stage_restarting", "Aggiornamento completato. Riavvio di HidaChat in corso..."},
        {"update_stage_backup", "Creazione backup di sicurezza dei binari..."},
        {"update_stage_rollback", "Ripristino della versione precedente dal backup..."},
        {"update_rollback_success", "Si è verificato un errore durante la sostituzione dei file. La versione precedente di HidaChat è stata ripristinata con successo:" & vbCrLf & vbCrLf & "{error}"},
        {"update_launcher_failed_title", "Avvio Aggiornamento Non Riuscito"},
        {"update_launcher_failed_prompt", "Impossibile avviare il processo di aggiornamento o lo script di fallback (ad esempio bloccato dall'antivirus, da criteri di sicurezza o file mancante):" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "HidaChat ha già chiuso le sessioni attive per preparare l'aggiornamento e deve chiudersi ora." & vbCrLf & vbCrLf & "Vuoi riavviare HidaChat adesso?"},
        {"update_restart_failed", "Impossibile riavviare HidaChat automaticamente:" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "Avvia HidaChat manualmente."},
        {"settings_corrupt_recovery_title", "Ripristino Impostazioni"},
        {"settings_corrupt_recovered_msg", "Il file di configurazione 'settings.json' risultava danneggiato ed è stato archiviato come '{file}'." & vbCrLf & vbCrLf & "Le impostazioni e gli account sono stati ripristinati con successo dall'ultimo backup (.bak) disponibile."},
        {"settings_corrupt_reset_title", "Errore Configurazione"},
        {"accounts_corrupt_title", "Errore Configurazione Account"},
        {"accounts_corrupt_msg", "La configurazione degli account in 'settings.json' risulta danneggiata o non valida e non è stato possibile caricarla." & vbCrLf & vbCrLf & "È stata creata una copia di sicurezza in '{file}'." & vbCrLf & vbCrLf & "Per proteggere i profili e le sessioni di accesso esistenti, il salvataggio automatico e la pulizia dei profili sono stati disabilitati. Ripristina o correggi manualmente il file."},
        {"settings_corrupt_reset_msg", "Il file di configurazione 'settings.json' risultava danneggiato ed è stato archiviato come '{file}'." & vbCrLf & vbCrLf & "Non è stato possibile recuperare un backup valido: l'applicazione è stata avviata con le impostazioni predefinite."},
        {"network_drive_warning_title", "Avviso Unità di Rete"},
        {"network_drive_warning_msg", "HidaChat è in esecuzione da un'unità di rete ({path})." & vbCrLf & vbCrLf & "Attenzione: Microsoft WebView2 non supporta l'archiviazione dei profili browser su unità di rete o condivisioni SMB. Questo causa frequentemente la disconnessione o la perdita della sessione di WhatsApp ad ogni riavvio." & vbCrLf & vbCrLf & "Si raccomanda di eseguire HidaChat da un disco locale (es. C:\HidaChat)."},
        {"network_drive_staging_info", "HidaChat è in esecuzione su un'unità di rete ({path})." & vbCrLf & vbCrLf & "Lo Staging Locale delle Sessioni è ATTIVO: le credenziali e i database vengono gestiti localmente e risincronizzati automaticamente sulla cartella di rete alla chiusura per prevenire disconnessioni di WebView2."},
        {"network_drive_section", "Unità di Rete"},
        {"enable_network_profile_staging", "Abilita staging locale per dischi di rete"},
        {"enable_network_profile_staging_hint", "Migliora la stabilità e previene la perdita della sessione WhatsApp quando l'app risiede su cartelle di rete (SMB/UNC)."},
        {"network_drive_session_conflict", "Attenzione: L'account '{name}' risulta già attivo su un altro computer ({machine}). L'uso simultaneo può causare disconnessioni."},
        {"secret_decrypt_error_title", "Avviso Decifratura Credenziali"},
        {"secret_decrypt_error_msg", "Impossibile decifrare la chiave Tailscale AuthKey memorizzata: la cartella dell'applicazione è stata aperta su un computer o profilo utente Windows differente rispetto a dove è stata salvata (la protezione DPAPI è vincolata alla macchina/utente locale)." & vbCrLf & vbCrLf & "Per riattivare l'integrazione con Tailscale, reinserisci l'AuthKey nelle Impostazioni."},
        {"folder_locked_title", "Cartella Applicazione in Uso"},
        {"folder_locked_msg", "La cartella di HidaChat è attualmente bloccata ed in uso da un'altra postazione o processo:" & vbCrLf & vbCrLf & "• Computer: {machine}" & vbCrLf & "• Utente: {user}" & vbCrLf & "• PID: {pid}" & vbCrLf & "• Avviato il: {time}" & vbCrLf & vbCrLf & "Per prevenire la corruzione dei profili WebView2 e dei dati di sessione, non è consentito avviare contemporaneamente più istanze dalla stessa cartella."},
        {"close", "Chiudi"},
        {"tab_hibernation_section", "Ibernazione Schede"},
        {"enable_tab_hibernation", "Abilita ibernazione schede inattive"},
        {"enable_tab_hibernation_hint", "Riduce il consumo di memoria RAM sospendendo le schede in background inattive. Si riattivano istantaneamente quando vengono selezionate."},
        {"tab_hibernation_timeout", "Tempo di inattività:"},
        {"cache_section", "Cache e Archiviazione"},
        {"disk_cache_limit", "Limite cache disco Chromium:"},
        {"disk_cache_limit_hint", "Limita lo spazio massimo su disco occupato dalla cache HTTP di Chromium per profilo (applicato alla ricarica della scheda)."},
        {"optimize_storage_btn", "Ottimizza Spazio (A Caldo)"},
        {"optimize_storage_hint", "Esegue la compattazione a caldo della cache HTTP e dei Service Worker per i profili attivi, senza disconnettere gli account."},
        {"optimize_storage_success_title", "Spazio Ottimizzato"},
        {"optimize_storage_success_msg", "Compattazione a caldo completata con successo! Cache HTTP e Service Worker compattati preservando le credenziali di accesso."},
        {"smart_clean_cache_btn", "Pulisci Cache (preserva login)"},
        {"smart_clean_cache_hint", "Elimina file temporanei, cache HTTP, shader e GPU senza disconnettere gli account (cookie, sessioni e IndexedDB rimangono intatti)."},
        {"smart_clean_cache_confirm_title", "Pulizia Cache"},
        {"smart_clean_cache_confirm_msg", "Vuoi eseguire la pulizia dei file temporanei e della cache browser per tutti gli account? Le sessioni di accesso e le credenziali verranno preservate."},
        {"smart_clean_cache_success_title", "Pulizia Completata"},
        {"smart_clean_cache_success_msg", "Pulizia cache completata con successo! Le sessioni degli account sono state preservate."},
        {"account_clean_cache", "Pulisci cache account"},
        {"account_mute_tab", "Disattiva audio scheda"},
        {"account_unmute_tab", "Attiva audio scheda"},
        {"account_copy_link", "Copia link chat / URL"},
        {"chat_link_copied", "Link copiato negli appunti!"},
        {"media_playing_tooltip", "Riproduzione audio in corso (fai clic per disattivare)"},
        {"media_muted_tooltip", "Audio disattivato (fai clic per riattivare)"},
        {"mute_active_tab_tooltip", "Disattiva/Attiva audio scheda attiva (Ctrl+M)"},
        {"copy_chat_link_tooltip", "Copia link chat / URL attivo"},
        {"hibernated_badge_tooltip", "Scheda ibernata (risveglio automatico al click)"},
        {"account_repair_tab", "Ripara scheda (ripristina database corrotto)"},
        {"account_move_left", "Sposta a sinistra"},
        {"account_move_right", "Sposta a destra"},
        {"account_move_up", "Sposta su"},
        {"account_move_down", "Sposta giù"},
        {"account_repair_confirm_title", "Ripara Scheda"},
        {"account_repair_confirm_msg", "Questa operazione ripristinerà il database locale e la cache dei service worker della scheda, quindi ricaricherà la pagina per risolvere schermate bianche o corruzioni dei dati. Continuare?"},
        {"account_repair_success_title", "Riparazione Completata"},
        {"account_repair_success_msg", "Lo storage della scheda è stato riparato e la pagina è stata ricaricata."},
        {"shutdown_dialog_title", "Chiusura di HidaChat"},
        {"shutdown_dialog_header", "Salvataggio dati e chiusura in corso..."},
        {"shutdown_stage_settings", "Salvataggio impostazioni e preferenze account..."},
        {"shutdown_stage_webviews", "Chiusura controllata delle sessioni browser..."},
        {"shutdown_stage_network_sync", "Sincronizzazione profili e chat su cartella di rete..."},
        {"shutdown_stage_tsnet", "Arresto proxy di rete e rilascio risorse..."},
        {"shutdown_stage_complete", "Finalizzazione e chiusura..."},
        {"tailscale_dialog_title", "Stato Connessione Tailscale"},
        {"tailscale_dialog_header", "Impossibile caricare {platform}: {name}"},
        {"tailscale_error_tsnet_needs_login", "Il nodo Tailscale integrato richiede l'autenticazione. Effettua il login per connetterti alla tua Tailnet e accedere al servizio."},
        {"tailscale_error_tsnet_stopped", "Il servizio Tailscale integrato (tsnet) non è in esecuzione o non è riuscito ad avviarsi."},
        {"tailscale_error_node_unreachable", "La connessione Tailscale è attiva, ma l'host remoto '{host}' non è raggiungibile o è spento. Verifica che il dispositivo remoto sia acceso e connesso alla tua Tailnet."},
        {"tailscale_error_client_disconnected", "Il client Tailscale non risulta attivo o connesso su questo computer. Avvia e connetti Tailscale, quindi riprova."},
        {"tailscale_error_generic_failure", "Impossibile raggiungere il server '{host}'. Si è verificato un errore di rete o timeout di connessione."},
        {"tailscale_error_tls_failure", "L'host remoto '{host}' ha presentato un certificato SSL/TLS non attendibile, scaduto o non valido. La verifica standard dei certificati HTTPS ha impedito una connessione non sicura."},
        {"tailscale_btn_retry", "Riprova"},
        {"tailscale_btn_login", "Accedi a Tailscale"},
        {"tailscale_btn_settings", "Apri Impostazioni"},
        {"tailscale_btn_close", "Chiudi"},
        {"agent_offline_banner_title", "Agente Offline / Non Raggiungibile"},
        {"agent_offline_banner_detail", "Tailscale è connesso, ma il servizio {platform} non risponde all'indirizzo server configurato ({url})."},
        {"agent_offline_banner_detail_generic", "Impossibile raggiungere {platform} all'indirizzo server configurato ({url}). Verifica la connessione o lo stato di Tailscale e riprova."},
        {"agent_offline_banner_btn_retry", "Riprova connessione"},
        {"agent_offline_banner_btn_settings", "Impostazioni account"},
        {"agent_offline_banner_status_label", "URL configurato"},
        {"agent_offline_banner_hint", "I popup automatici di connessione sono sospesi per questa scheda. Premi Riprova connessione o Ricarica (F5 / Ctrl+R) per verificare nuovamente."},
        {"storage_recovery_dialog_title", "Ripristino Integrità Storage"},
        {"storage_recovery_dialog_header", "Ripristino storage locale e database in corso..."},
        {"storage_recovery_stage_checking", "Verifica integrità IndexedDB e storage per {account}..."},
        {"storage_recovery_stage_detected", "Rilevata corruzione dello storage per {account}. Rigenerazione database..."},
        {"storage_recovery_stage_repairing", "Pulizia cache IndexedDB/ServiceWorker corrotte (sessioni salvaguardate)..."},
        {"storage_recovery_stage_reloading", "Ricaricamento vista web e inizializzazione database pulito..."},
        {"storage_recovery_stage_completed", "Ripristino storage completato con successo!"},
        {"whatsapp_storage_recovery_confirm_title", "Problema Database WhatsApp Rilevato"},
        {"whatsapp_storage_recovery_confirm_msg", "HidaChat ha rilevato un errore nel database locale per '{account}' ({platform})." & vbCrLf & vbCrLf & "Il ripristino di IndexedDB cancellerà le chiavi locali della sessione WhatsApp e richiederà una nuova scansione del codice QR." & vbCrLf & vbCrLf & "Vuoi azzerare il database locale adesso? Scegli No per mantenere intatti i dati della sessione corrente."},
        {"shutdown_block_reason", "Chiusura delle sessioni chat e salvataggio database locali..."},
        {"shutdown_stage_saving_account", "Salvataggio di {account} sulla cartella di rete..."},
        {"shutdown_stage_network_retry", "Rete interrotta ({account}) — dati in cache locale, nuovo tentativo tra 1s (#{attempt})..."},
        {"shutdown_cancel_network_wait", "Mantieni in cache locale ed esci"},
        {"share_whatsapp_across_pcs_label", "Condividi sessione WhatsApp tra tutti i PC (Roaming Portabile)"},
        {"share_whatsapp_across_pcs_hint", "Un solo login WhatsApp vale su tutti i PC che usano questa cartella di rete. Pulisce automaticamente i cookie DPAPI al cambio PC e salva WhatsApp per primo alla chiusura."},
        {"translation_privacy_title", "Informativa sulla Privacy e Traduzioni"},
        {"translation_privacy_header", "Autorizzazione Traduzione Messaggi"},
        {"translation_privacy_body", "Per tradurre i messaggi di chat non ancora presenti nella cache locale, il relativo testo verrà inviato al fornitore di traduzione configurato ({provider})." & vbLf & vbLf & "I provider in cloud (come Google Translate) trasmettono il contenuto dei messaggi a server remoti. Puoi anche configurare un provider locale o self-hosted (LibreTranslate, Ollama, LM Studio) nelle Impostazioni per mantenere tutti i dati sul tuo computer." & vbLf & vbLf & "Vuoi autorizzare la traduzione dei messaggi?"},
        {"translation_privacy_allow", "Consenti e Attiva"},
        {"translation_privacy_settings", "Configura Provider..."},
        {"translation_consent_declined", "Traduzione annullata: consenso privacy non concesso"},
        {"translation_provider", "Fornitore di Traduzione"},
        {"translation_privacy_consent_checkbox", "Acconsento all'invio del testo dei messaggi al provider di traduzione selezionato"},
        {"translation_url", "URL Endpoint:"},
        {"translation_model", "Nome Modello:"},
        {"translation_api_key", "Chiave API (opzionale):"},
        {"translation_test_btn", "Testa Connessione"},
        {"translation_test_success", "✓ Connesso con successo ({latency} ms)"},
        {"translation_test_failure", "✗ Connessione non riuscita: {error}"},
        {"translation_provider_unreachable", "Traduzione non riuscita: Provider non raggiungibile"},
        {"translation_rate_limit_hint", "Limite richieste raggiunto. Attendi qualche minuto o cambia fornitore."},
        {"bulk_err_phone_missing", "Numero di telefono mancante"},
        {"bulk_err_phone_invalid", "Numero di telefono non valido"},
        {"bulk_err_recipient_missing", "Nessun username o numero di telefono specificato"},
        {"bulk_err_draft_detected", "Bozza preesistente rilevata nel campo di testo: invio interrotto per prevenire invii errati"},
        {"bulk_err_send_rejected", "Azione di invio non accettata dal client o pressione di invio ignorata"},
        {"bulk_err_send_timeout", "Timeout durante l'attesa della conferma di invio del client"},
        {"bulk_err_number_not_registered", "Numero non registrato su WhatsApp"},
        {"bulk_err_user_not_found", "Utente o numero non trovato su Telegram"},
        {"bulk_status_stopping", "Arresto in corso..."},
        {"bulk_status_cancelled", "Invio interrotto dall'utente."},
        {"bulk_status_interrupted", "Interrotto"},
        {"bulk_title_cancelled", "Invio Interrotto"},
        {"bulk_status_completed", "Completato"},
        {"bulk_status_failed", "Errore durante l'invio: {0}"},
        {"bulk_csv_delimiter_label", "Separatore CSV:"},
        {"bulk_csv_delimiter_auto", "Rileva automaticamente"},
        {"bulk_csv_delimiter_comma", "Virgola (,)"},
        {"bulk_csv_delimiter_semicolon", "Punto e virgola (;)"},
        {"bulk_csv_delimiter_tab", "Tabulazione (\t)"},
        {"bulk_csv_ambiguous_title", "Seleziona Separatore CSV"},
        {"bulk_csv_ambiguous_message", "Il separatore CSV nel file '{file}' è ambiguo. Seleziona quale separatore utilizzare per analizzare le colonne:"},
        {"bulk_csv_candidate_columns", "{cols} colonne rilevate"},
        {"bulk_csv_preview_label", "Anteprima colonne (prima riga):"}
    }


    ''' <summary>Dizionario di localizzazione nativa per l'interfaccia in lingua Francese.</summary>
    Public Shared ReadOnly FrStrings As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
        {"settings", "Paramètres"},
        {"theme", "Thème"},
        {"system", "Système"},
        {"light", "Clair"},
        {"dark", "Sombre"},
        {"match_cohesive", "Harmonisez ce paramètre dans vos applications pour un aspect cohérent."},
        {"accent_color", "Couleur d'accentuation"},
        {"manage_accounts", "Gestion des comptes"},
        {"add_account", "Ajouter un compte"},
        {"add_whatsapp_account", "Ajouter un compte WhatsApp"},
        {"add_telegram_account", "Ajouter un compte Telegram"},
        {"add_openclaw_account", "Ajouter un compte OpenClaw"},
        {"add_hermes_account", "Ajouter un compte Hermes Agent"},
        {"add_discord_account", "Ajouter un compte Discord"},
        {"openclaw_server_url", "URL Passerelle / Tailscale :"},
        {"openclaw_auth_token", "Jeton d'authentification Passerelle :"},
        {"test_connection", "Tester la connexion"},
        {"connection_testing", "Vérification..."},
        {"connection_success", "✓ En ligne"},
        {"connection_failed", "✗ Inaccessible"},
        {"connection_tls_error", "✗ Erreur de certificat SSL/TLS"},
        {"connection_auth_failed", "⚠ Échec d'authentification"},
        {"connection_service_error", "✗ Erreur de service (HTTP {code})"},
        {"connection_timeout", "✗ Délai de connexion dépassé"},
        {"connection_tooltip_online", "Connexion réussie (HTTP {code}) via {endpoint}."},
        {"connection_tooltip_auth_failed", "Authentification refusée (HTTP {code}) sur {endpoint}. Vérifiez votre jeton d'authentification ou clé API."},
        {"connection_tooltip_service_error", "Serveur accessible sur {endpoint}, mais le service a renvoyé HTTP {code}."},
        {"connection_tooltip_timeout", "La connexion à {endpoint} a expiré après {seconds}s."},
        {"connection_tooltip_unreachable", "Impossible d'atteindre {endpoint} : {error}"},
        {"openclaw_insecure_tls", "Ignorer la vérification du certificat SSL/TLS (non sécurisé)"},
        {"select_platform", "Sélectionner la plateforme"},
        {"always_show_tab_bar", "Toujours afficher la barre des onglets"},
        {"updates", "Mises à jour"},
        {"check_updates_launch", "Rechercher les mises à jour au démarrage"},
        {"check_now", "Vérifier maintenant"},
        {"devtools", "Outils de développement"},
        {"debug_active_tab", "Déboguer l'onglet actif"},
        {"delete_account_title", "Supprimer le compte"},
        {"delete_account_confirm", "Supprimer ""{name}"" ? Toutes les données de ce compte seront supprimées."},
        {"delete_account_last", "Vous ne pouvez pas supprimer le seul compte actif."},
        {"cancel", "Annuler"},
        {"delete", "Supprimer"},
        {"rename", "Renommer"},
        {"account_switch_error", "Erreur lors du changement de compte : "},
        {"dialog_title_error", "Erreur"},
        {"language", "Langue"},
        {"translate_to_lang", "Traduire en {lang}"},
        {"translate_all_messages", "Traduire tous les messages"},
        {"toggle_window", "Afficher / Masquer la fenêtre"},
        {"exit", "Quitter"},
        {"translate_message_button", "Bouton de traduction du message"},
        {"keep_app_in_english", "Conserver l'interface en anglais"},
        {"full_page_translation", "Traduire toute la page"},
        {"show_translate_all_messages_button", "Bouton de traduction de tous les messages dans la barre"},
        {"reload_active_tab", "Recharger l'onglet actif"},
        {"use_beta_channel", "Utiliser le canal de mise à jour bêta"},
        {"notifications", "Notifications"},
        {"show_message_popup", "Afficher la notification popup"},
        {"popup_new_message", "Nouveau message reçu"},
        {"popup_unread_messages", "{count} messages non lus"},
        {"popup_image_message", "A envoyé une image"},
        {"settings_cat_general", "Général"},
        {"settings_cat_accounts", "Comptes"},
        {"settings_cat_translation", "Traduction"},
        {"settings_cat_network", "Réseau & Tailscale"},
        {"settings_cat_css", "Apparence & CSS"},
        {"settings_cat_storage", "Stockage & Performance"},
        {"settings_cat_about", "À propos & Mises à jour"},
        {"settings_sub_general", "Thème, langue, notifications et correcteur orthographique"},
        {"settings_sub_accounts", "Gérer les plateformes de messagerie, passerelles et identifiants"},
        {"settings_sub_translation", "Options de traduction et configuration des fournisseurs IA"},
        {"settings_sub_network", "Connectivité Tailnet intégrée et préparation des profils locaux"},
        {"settings_sub_css", "Règles CSS personnalisées et préréglages d'affichage pour les chats web"},
        {"settings_sub_storage", "Suspension des onglets inactifs, limites du cache disque et nettoyage"},
        {"settings_sub_about", "Détails de la version, canaux de mise à jour et diagnostics"},
        {"tsnet_section_title", "Tailscale Intégré (tsnet)"},
        {"tsnet_section_desc", "Permet d'accéder aux hôtes privés de votre Tailnet (*.ts.net ou 100.x.y.z) en mode 100% portable sans installer Tailscale."},
        {"tsnet_authkey_label", "AuthKey (optionnel) :"},
        {"tsnet_authkey_tooltip", "Clé tskey-auth-... pour l'enregistrement automatique du nœud sans connexion au navigateur"},
        {"account_use_tailscale", "Utiliser le nœud Tailscale intégré (tsnet portable)"},
        {"account_insecure_tls", "Ignorer la vérification du certificat SSL/TLS (non sécurisé)"},
        {"accounts_count_info", "Comptes configurés : {count} sur {max}"},
        {"max_accounts_reached", "Limite maximale de {max} comptes atteinte."},
        {"max_accounts_downgrade_notice", "Avis de déclassement : vous avez {count} comptes actifs dépassant la limite maximale de {max}. Les comptes existants sont conservés et opérationnels, mais l'ajout de nouveaux comptes est désactivé jusqu'à ce que vous soyez sous la limite."},
        {"accounts_downgrade_blocked", "Impossible d'ajouter un compte : vous avez {count} comptes configurés pour une limite de {max}. Supprimez un ou plusieurs comptes ou augmentez la limite pour en ajouter de nouveaux."},
        {"max_accounts", "Comptes maximum :"},
        {"about", "À propos"},
        {"about_title", "À propos de HidaChat"},
        {"app_description", "Client de bureau multi-comptes léger et portable pour Windows (WhatsApp, Telegram, OpenClaw, Hermes)."},
        {"author", "Auteur"},
        {"release_date", "Date de version"},
        {"license", "Licence"},
        {"runtime_environment", "Environnement et Framework"},
        {"portable_directory", "Répertoire de données portable"},
        {"github_repository", "Dépôt GitHub"},
        {"report_issue", "Signaler un problème"},
        {"view_releases", "Voir les versions"},
        {"bulk_sender", "Envoi en masse Excel / CSV"},
        {"custom_css", "CSS Personnalisé"},
        {"enable_custom_css", "Activer les règles CSS personnalisées"},
        {"custom_css_placeholder", "/* Écrivez ou collez ici votre CSS personnalisé pour WhatsApp et Telegram Web */"},
        {"apply_css", "Appliquer le CSS"},
        {"css_applied", "CSS appliqué avec succès !"},
        {"css_preset_oled", "OLED Noir Pur"},
        {"css_preset_compact", "Disposition compacte"},
        {"css_preset_font", "Police moderne"},
        {"css_preset_reset", "Effacer"},
        {"contact_online", "En ligne"},
        {"contact_typing", "écrit..."},
        {"spellchecker", "Correcteur orthographique"},
        {"enable_spellchecker", "Activer le correcteur orthographique dans les champs de saisie"},
        {"spellchecker_language", "Langue du dictionnaire"},
        {"spellchecker_lang_auto", "Automatique (suivre la langue de l'app)"},
        {"spellchecker_restart_hint", "Les modifications s'appliqueront après le rechargement des onglets ou le redémarrage de HidaChat."},
        {"dnd_mode", "Mode Ne pas déranger"},
        {"dnd_enable", "Désactiver toutes les notifications et les sons"},
        {"dnd_duration", "Durée"},
        {"dnd_30m", "Pendant 30 minutes"},
        {"dnd_1h", "Pendant 1 heure"},
        {"dnd_2h", "Pendant 2 heures"},
        {"dnd_8h", "Pendant 8 heures"},
        {"dnd_indefinite", "Jusqu'à désactivation"},
        {"dnd_active_until", "Ne pas déranger actif jusqu'à {time}"},
        {"dnd_active_indefinite", "Ne pas déranger actif (indéfini)"},
        {"privacy_mode", "Mode Confidentialité (Flou)"},
        {"privacy_mode_enable_tooltip", "Activer le Mode Confidentialité / Flou (Alt+P)"},
        {"privacy_mode_disable_tooltip", "Mode Confidentialité actif — Cliquez ou appuyez sur Alt+P pour désactiver"},
        {"app_lock_section", "Sécurité et Verrouillage"},
        {"app_lock_enable", "Activer le verrouillage de l'application (PIN / Mot de passe maître)"},
        {"app_lock_hint", "Protégez HidaChat avec un code PIN ou un mot de passe au démarrage, après inactivité ou instantanément avec Ctrl+L."},
        {"app_lock_on_startup", "Verrouiller automatiquement au démarrage"},
        {"app_lock_idle_timeout", "Verrouillage auto après inactivité :"},
        {"app_lock_idle_never", "Jamais (manuel uniquement)"},
        {"app_lock_idle_5m", "5 minutes"},
        {"app_lock_idle_15m", "15 minutes"},
        {"app_lock_idle_30m", "30 minutes"},
        {"app_lock_idle_60m", "60 minutes"},
        {"app_lock_current_pin", "PIN / Mot de passe actuel"},
        {"app_lock_new_pin", "Nouveau PIN / Mot de passe (min. 4 caractères)"},
        {"app_lock_confirm_pin", "Confirmer le PIN / Mot de passe"},
        {"app_lock_save_pin_btn", "Enregistrer le PIN / Mot de passe"},
        {"app_lock_update_pin_btn", "Mettre à jour le PIN / Mot de passe"},
        {"app_lock_lock_now_btn", "Verrouiller maintenant (Ctrl+L)"},
        {"app_lock_status_disabled", "Désactivé"},
        {"app_lock_status_active", "Actif"},
        {"app_lock_status_pin_required", "PIN requis"},
        {"app_lock_enter_current_to_disable", "Saisissez votre PIN / mot de passe actuel pour désactiver le verrouillage."},
        {"app_lock_wrong_current_pin", "Le PIN / mot de passe actuel est incorrect."},
        {"app_lock_pin_too_short", "Le PIN / mot de passe doit contenir au moins 4 caractères."},
        {"app_lock_pin_mismatch", "La confirmation du PIN / mot de passe ne correspond pas."},
        {"app_lock_pin_saved", "PIN / mot de passe enregistré. Le verrouillage de l'application est actif."},
        {"app_lock_disabled_toast", "Verrouillage de l'application désactivé."},
        {"app_lock_tooltip", "Verrouiller l'application (Ctrl+L)"},
        {"app_lock_overlay_title", "HidaChat est verrouillé"},
        {"app_lock_overlay_subtitle", "Saisissez votre PIN ou mot de passe maître pour déverrouiller."},
        {"app_lock_unlock_btn", "Déverrouiller"},
        {"app_lock_wrong_pin", "PIN ou mot de passe maître incorrect."},
        {"app_lock_cooldown_msg", "Trop de tentatives échouées. Réessayez dans {seconds}s."},
        {"update_insufficient_permissions", "Impossible de mettre à jour automatiquement." & vbCrLf & "L'application n'a pas les droits d'écriture dans le dossier d'installation." & vbCrLf & vbCrLf & "Veuillez déplacer l'application vers un dossier utilisateur accessible en écriture (ex. Documents, Bureau ou clé USB)." & vbCrLf & "Évitez les chemins système protégés tels que C:\Program Files / C:\Programmi." & vbCrLf & vbCrLf & "Version disponible : v{version}"},
        {"update_insufficient_permissions_title", "Autorisations insuffisantes"},
        {"update_missing_checksum", "Impossible de vérifier l'intégrité de la mise à jour." & vbCrLf & vbCrLf & "Aucune somme de contrôle cryptographique SHA-256 valide n'a été fournie avec cette version sur GitHub." & vbCrLf & vbCrLf & "La mise à jour a été annulée pour des raisons de sécurité."},
        {"update_integrity_failed_title", "Erreur d'Intégrité de Mise à Jour"},
        {"update_checksum_mismatch", "Échec de la vérification d'intégrité !" & vbCrLf & vbCrLf & "L'empreinte cryptographique SHA-256 du fichier de mise à jour téléchargé ne correspond pas à celle attendue :" & vbCrLf & vbCrLf & "Calculé : {computed}" & vbCrLf & "Attendu :  {expected}" & vbCrLf & vbCrLf & "La mise à jour a été interrompue pour garantir la sécurité du système."},
        {"update_download_error", "Le téléchargement de la mise à jour a échoué ou le délai a expiré :" & vbCrLf & vbCrLf & "{error}"},
        {"update_download_error_title", "Erreur de Téléchargement"},
        {"update_signature_invalid", "La vérification de la signature numérique a échoué sur l'exécutable de mise à jour." & vbCrLf & vbCrLf & "L'installation a été interrompue pour des raisons de sécurité."},
        {"update_already_latest", "Vous disposez déjà de la version la plus récente (v{version}) !"},
        {"update_already_latest_title", "À jour"},
        {"update_no_new_version", "La version distante (v{remote}) est antérieure ou égale à la version actuelle (v{current})."},
        {"update_no_new_version_title", "Mise à jour"},
        {"update_available_prompt", "Une nouvelle version de HidaChat (v{version}) est disponible !" & vbCrLf & vbCrLf & "Souhaitez-vous télécharger et installer la mise à jour maintenant ?"},
        {"update_available_title", "Mise à jour disponible"},
        {"update_install_error", "Une erreur est survenue lors de l'installation de la mise à jour :" & vbCrLf & vbCrLf & "{error}"},
        {"update_install_error_title", "Erreur de mise à jour"},
        {"update_check_failed", "Échec de la recherche de mises à jour :" & vbCrLf & vbCrLf & "{error}"},
        {"update_check_failed_network", "Impossible de vérifier les mises à jour. Veuillez vérifier votre connexion Internet ou réessayer plus tard."},
        {"update_check_failed_network_detail", "Impossible de vérifier les mises à jour. Veuillez vérifier votre connexion Internet ou réessayer plus tard." & vbCrLf & vbCrLf & "Détails : {error}"},
        {"update_check_timeout", "La demande de vérification des mises à jour a expiré (délai dépassé). Veuillez vérifier votre connexion Internet et réessayer plus tard."},
        {"update_check_rate_limited", "Limite de requêtes de l'API GitHub dépassée (HTTP {code}). Les vérifications non authentifiées sont limitées à 60 requêtes par heure. Veuillez réessayer plus tard."},
        {"update_check_rate_limited_reset", "Limite de requêtes de l'API GitHub dépassée (HTTP {code}). Les vérifications non authentifiées sont limitées à 60 requêtes par heure. Veuillez réessayer après {resetTime}."},
        {"update_check_http_404", "Aucune version publiée n'a été trouvée sur GitHub pour le canal de mise à jour sélectionné (HTTP 404)."},
        {"update_check_http_error", "GitHub a renvoyé une erreur HTTP lors de la recherche de mises à jour : HTTP {code} ({reason})."},
        {"update_check_failed_title", "Vérification des mises à jour"},
        {"update_no_asset", "Aucun package de mise à jour n'est associé à la version distante."},
        {"update_dialog_title", "Mise à jour HidaChat"},
        {"update_already_in_progress", "Une mise à jour est déjà en cours pour cette installation. Veuillez attendre qu'elle se termine."},
        {"update_stage_downloading", "Téléchargement du package de mise à jour ({version})..."},
        {"update_stage_download_progress", "{downloadedMb} Mo téléchargés sur {totalMb} Mo ({percent}%)"},
        {"update_stage_verifying", "Vérification de l'intégrité SHA-256 et de la signature numérique..."},
        {"update_stage_extracting", "Extraction des fichiers de mise à jour..."},
        {"update_stage_closing", "Fermeture de HidaChat et préparation du remplacement des fichiers..."},
        {"update_stage_copying", "Application de la mise à jour et remplacement des fichiers..."},
        {"update_stage_restarting", "Mise à jour terminée. Redémarrage de HidaChat..."},
        {"update_stage_backup", "Création d'une copie de sauvegarde des fichiers..."},
        {"update_stage_rollback", "Restauration de la version précédente depuis la sauvegarde..."},
        {"update_rollback_success", "Une erreur est survenue lors du remplacement des fichiers. La version précédente de HidaChat a été restaurée avec succès :" & vbCrLf & vbCrLf & "{error}"},
        {"update_launcher_failed_title", "Échec du Lancement de la Mise à Jour"},
        {"update_launcher_failed_prompt", "Impossible de lancer le processus de mise à jour ou le script de secours (par exemple bloqué par l'antivirus, une stratégie de sécurité ou fichier manquant) :" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "HidaChat a déjà fermé les sessions actives pour préparer la mise à jour et doit maintenant se fermer." & vbCrLf & vbCrLf & "Voulez-vous redémarrer HidaChat maintenant ?"},
        {"update_restart_failed", "Impossible de redémarrer HidaChat automatiquement :" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "Veuillez démarrer HidaChat manuellement."},
        {"settings_corrupt_recovery_title", "Récupération des Paramètres"},
        {"settings_corrupt_recovered_msg", "Le fichier de configuration 'settings.json' était corrompu et a été archivé sous '{file}'." & vbCrLf & vbCrLf & "Les paramètres et les comptes ont été restaurés avec succès à partir de la dernière sauvegarde (.bak) disponible."},
        {"settings_corrupt_reset_title", "Erreur de Configuration"},
        {"accounts_corrupt_title", "Erreur de Configuration des Comptes"},
        {"accounts_corrupt_msg", "La configuration des comptes dans 'settings.json' est corrompue ou invalide et n'a pas pu être chargée." & vbCrLf & vbCrLf & "Une copie de sécurité a été créée sous '{file}'." & vbCrLf & vbCrLf & "Pour protéger les profils et les sessions de connexion existants, l'enregistrement automatique et le nettoyage des profils ont été désactivés. Veuillez restaurer ou corriger le fichier manuellement."},
        {"settings_corrupt_reset_msg", "Le fichier de configuration 'settings.json' était corrompu et a été archivé sous '{file}'." & vbCrLf & vbCrLf & "Une sauvegarde valide n'a pas pu être récupérée : l'application a démarré avec les paramètres par défaut."},
        {"network_drive_warning_title", "Avertissement Lecteur Réseau"},
        {"network_drive_warning_msg", "HidaChat s'exécute à partir d'un lecteur réseau ({path})." & vbCrLf & vbCrLf & "Attention : Microsoft WebView2 ne prend pas en charge le stockage des profils de navigation sur des partages réseau ou SMB. Cela entraîne fréquemment la perte de session ou la déconnexion de WhatsApp Web au redémarrage." & vbCrLf & vbCrLf & "Il est fortement recommandé d'exécuter HidaChat depuis un disque local (ex. C:\HidaChat)."},
        {"network_drive_staging_info", "HidaChat s'exécute depuis un lecteur réseau ({path})." & vbCrLf & vbCrLf & "Le relais local des sessions est ACTIF : les données de session sont traitées localement et synchronisées sur le partage réseau à la fermeture pour éviter la perte de session WebView2."},
        {"network_drive_section", "Lecteurs Réseau"},
        {"enable_network_profile_staging", "Activer le relais local pour les lecteurs réseau"},
        {"enable_network_profile_staging_hint", "Améliore la stabilité et évite la déconnexion de WhatsApp lors de l'exécution sur un partage réseau (SMB/UNC)."},
        {"network_drive_session_conflict", "Attention : Le compte '{name}' semble actif sur un autre ordinateur ({machine}). L'utilisation simultanée peut entraîner des déconnexions."},
        {"secret_decrypt_error_title", "Avertissement de Déchiffrement des Identifiants"},
        {"secret_decrypt_error_msg", "Impossible de déchiffrer la clé Tailscale AuthKey enregistrée : le dossier de l'application a été ouvert sur un ordinateur ou un profil utilisateur Windows différent (la protection DPAPI est liée à la machine locale)." & vbCrLf & vbCrLf & "Pour réactiver l'intégration Tailscale, veuillez saisir à nouveau l'AuthKey dans les Paramètres."},
        {"folder_locked_title", "Dossier d'Application en Cours d'Utilisation"},
        {"folder_locked_msg", "Le dossier HidaChat est actuellement verrouillé et utilisé par un autre poste ou processus :" & vbCrLf & vbCrLf & "• Ordinateur : {machine}" & vbCrLf & "• Utilisateur : {user}" & vbCrLf & "• PID : {pid}" & vbCrLf & "• Démarré le : {time}" & vbCrLf & vbCrLf & "Pour éviter toute corruption des profils WebView2 et des sessions, l'exécution simultanée depuis le même dossier n'est pas autorisée."},
        {"close", "Fermer"},
        {"tab_hibernation_section", "Mise en Veille des Onglets"},
        {"enable_tab_hibernation", "Activer la mise en veille des onglets inactifs"},
        {"enable_tab_hibernation_hint", "Réduit l'utilisation de la RAM en suspendant les onglets d'arrière-plan inactifs. Ils reprennent instantanément lors de la sélection."},
        {"tab_hibernation_timeout", "Délai d'inactivité :"},
        {"cache_section", "Cache et Stockage"},
        {"disk_cache_limit", "Limite du cache disque Chromium :"},
        {"disk_cache_limit_hint", "Limite l'espace disque utilisé par le cache HTTP Chromium par profil (appliqué au rechargement de l'onglet)."},
        {"optimize_storage_btn", "Optimiser l'espace (À chaud)"},
        {"optimize_storage_hint", "Exécute un compactage à chaud du cache HTTP et des Service Workers pour les profils actifs, sans déconnecter les comptes."},
        {"optimize_storage_success_title", "Espace Optimisé"},
        {"optimize_storage_success_msg", "Compactage à chaud terminé avec succès ! Cache HTTP et Service Workers compactés en préservant les identifiants de connexion."},
        {"smart_clean_cache_btn", "Nettoyer le cache (garder session)"},
        {"smart_clean_cache_hint", "Supprime les fichiers temporaires, le cache HTTP, shaders et GPU sans déconnecter les comptes (cookies, sessions et IndexedDB restent intacts)."},
        {"smart_clean_cache_confirm_title", "Nettoyage du Cache"},
        {"smart_clean_cache_confirm_msg", "Voulez-vous nettoyer les fichiers temporaires et les caches de navigation pour tous les comptes ? Les sessions et identifiants seront préservés."},
        {"smart_clean_cache_success_title", "Cache Nettoyé"},
        {"smart_clean_cache_success_msg", "Nettoyage du cache terminé avec succès ! Les sessions de compte ont été préservées."},
        {"account_clean_cache", "Nettoyer le cache du compte"},
        {"account_mute_tab", "Couper le son de l'onglet"},
        {"account_unmute_tab", "Activer le son de l'onglet"},
        {"account_copy_link", "Copier le lien du chat / URL"},
        {"chat_link_copied", "Lien copié dans le presse-papiers !"},
        {"media_playing_tooltip", "Lecture audio en cours (cliquez pour couper le son)"},
        {"media_muted_tooltip", "Son coupé (cliquez pour réactiver le son)"},
        {"mute_active_tab_tooltip", "Couper/Activer le son de l'onglet actif (Ctrl+M)"},
        {"copy_chat_link_tooltip", "Copier le lien du chat / URL actif"},
        {"hibernated_badge_tooltip", "Onglet en veille (reprise automatique au clic)"},
        {"account_repair_tab", "Réparer l'onglet (réinitialiser base de données)"},
        {"account_move_left", "Déplacer à gauche"},
        {"account_move_right", "Déplacer à droite"},
        {"account_move_up", "Monter"},
        {"account_move_down", "Descendre"},
        {"account_repair_confirm_title", "Réparer l'onglet"},
        {"account_repair_confirm_msg", "Cette opération réinitialisera la base de données locale et le cache des service workers de l'onglet, puis rechargera la page pour corriger les écrans blancs. Continuer ?"},
        {"account_repair_success_title", "Réparation terminée"},
        {"account_repair_success_msg", "Le stockage de l'onglet a été réparé et la page a été rechargée."},
        {"shutdown_dialog_title", "Fermeture de HidaChat"},
        {"shutdown_dialog_header", "Enregistrement des données et fermeture..."},
        {"shutdown_stage_settings", "Enregistrement des paramètres et préférences..."},
        {"shutdown_stage_webviews", "Arrêt contrôlé des processus de navigation..."},
        {"shutdown_stage_network_sync", "Synchronisation des profils et discussions sur le réseau..."},
        {"shutdown_stage_tsnet", "Arrêt du proxy réseau et libération des verrous..."},
        {"shutdown_stage_complete", "Finalisation et fermeture..."},
        {"tailscale_dialog_title", "État de la connexion Tailscale"},
        {"tailscale_dialog_header", "Impossible de charger {platform} : {name}"},
        {"tailscale_error_tsnet_needs_login", "Le nœud Tailscale intégré nécessite une authentification. Veuillez vous connecter à votre Tailnet pour accéder au service."},
        {"tailscale_error_tsnet_stopped", "Le service Tailscale intégré (tsnet) n'est pas en cours d'exécution ou n'a pas pu démarrer."},
        {"tailscale_error_node_unreachable", "La connexion Tailscale est active, mais l'hôte distant '{host}' est inaccessible ou éteint. Veuillez vérifier que l'appareil distant est allumé et connecté à votre Tailnet."},
        {"tailscale_error_client_disconnected", "Le client Tailscale n'est pas actif ou déconnecté sur cet ordinateur. Veuillez démarrer et connecter Tailscale, puis réessayez."},
        {"tailscale_error_generic_failure", "Impossible d'atteindre le serveur '{host}'. Une erreur réseau ou un délai d'attente s'est produit."},
        {"tailscale_error_tls_failure", "L'hôte distant '{host}' a présenté un certificat SSL/TLS non fiable, expiré ou non valide. La vérification standard des certificats HTTPS a empêché une connexion non sécurisée."},
        {"tailscale_btn_retry", "Réessayer"},
        {"tailscale_btn_login", "Se connecter à Tailscale"},
        {"tailscale_btn_settings", "Ouvrir les Paramètres"},
        {"tailscale_btn_close", "Fermer"},
        {"agent_offline_banner_title", "Agent hors ligne / Injoignable"},
        {"agent_offline_banner_detail", "Tailscale est connecté, mais le service {platform} ne répond pas à l'URL serveur configurée ({url})."},
        {"agent_offline_banner_detail_generic", "Impossible d'atteindre {platform} à l'URL serveur configurée ({url}). Vérifiez la connexion ou l'état de Tailscale puis réessayez."},
        {"agent_offline_banner_btn_retry", "Réessayer la connexion"},
        {"agent_offline_banner_btn_settings", "Paramètres du compte"},
        {"agent_offline_banner_status_label", "URL configurée"},
        {"agent_offline_banner_hint", "Les fenêtres contextuelles automatiques sont suspendues pour cet onglet. Cliquez sur Réessayer la connexion ou Actualiser (F5 / Ctrl+R) pour vérifier à nouveau."},
        {"storage_recovery_dialog_title", "Récupération de l'intégrité du stockage"},
        {"storage_recovery_dialog_header", "Réparation du stockage local et de la base de données..."},
        {"storage_recovery_stage_checking", "Vérification de l'intégrité d'IndexedDB et du stockage pour {account}..."},
        {"storage_recovery_stage_detected", "Corruption du stockage détectée pour {account}. Reconstruction de la base de données..."},
        {"storage_recovery_stage_repairing", "Nettoyage des caches IndexedDB/ServiceWorker corrompus (sessions préservées)..."},
        {"storage_recovery_stage_reloading", "Rechargement de la vue web et initialisation d'une base saine..."},
        {"storage_recovery_stage_completed", "Récupération du stockage terminée avec succès !"},
        {"whatsapp_storage_recovery_confirm_title", "Problème de base de données WhatsApp détecté"},
        {"whatsapp_storage_recovery_confirm_msg", "HidaChat a détecté une erreur de base de données locale pour '{account}' ({platform})." & vbCrLf & vbCrLf & "La réinitialisation d'IndexedDB effacera les clés locales de session WhatsApp et nécessitera de scanner à nouveau le code QR." & vbCrLf & vbCrLf & "Voulez-vous réinitialiser la base de données locale maintenant ? Choisissez Non pour conserver vos données de session actuelles."},
        {"shutdown_block_reason", "Fermeture des sessions de chat et sauvegarde des bases de données locales..."},
        {"shutdown_stage_saving_account", "Enregistrement de {account} sur le dossier réseau..."},
        {"shutdown_stage_network_retry", "Réseau interrompu ({account}) — données en cache local, nouvelle tentative dans 1s (#{attempt})..."},
        {"shutdown_cancel_network_wait", "Garder en cache local et quitter"},
        {"share_whatsapp_across_pcs_label", "Partager la session WhatsApp entre PC (Roaming Portable)"},
        {"share_whatsapp_across_pcs_hint", "Une seule connexion WhatsApp fonctionne sur tous les PC utilisant ce dossier réseau. Nettoie automatiquement les cookies DPAPI lors du changement de PC et enregistre WhatsApp en premier."},
        {"translation_privacy_title", "Avis de Confidentialité et Traduction"},
        {"translation_privacy_header", "Autorisation de Traduction des Messages"},
        {"translation_privacy_body", "Pour traduire les messages de chat non encore en cache local, leur texte sera envoyé au fournisseur configuré ({provider})." & vbLf & vbLf & "Les services cloud (ex. Google Translate) transmettent le contenu à des serveurs distants. Vous pouvez aussi configurer un fournisseur local ou auto-hébergé (LibreTranslate, Ollama, LM Studio) dans les Paramètres pour préserver votre confidentialité." & vbLf & vbLf & "Souhaitez-vous autoriser la traduction des messages ?"},
        {"translation_privacy_allow", "Autoriser et Activer"},
        {"translation_privacy_settings", "Configurer Fournisseur..."},
        {"translation_consent_declined", "Traduction annulée : consentement requis"},
        {"translation_provider", "Fournisseur de Traduction"},
        {"translation_privacy_consent_checkbox", "J'accepte d'envoyer le texte des messages au fournisseur de traduction sélectionné"},
        {"translation_url", "URL du Point de Terminaison :"},
        {"translation_model", "Nom du Modèle :"},
        {"translation_api_key", "Clé API (optionnel) :"},
        {"translation_test_btn", "Tester la Connexion"},
        {"translation_test_success", "✓ Connexion réussie ({latency} ms)"},
        {"translation_test_failure", "✗ Échec de la connexion : {error}"},
        {"translation_provider_unreachable", "Traduction échouée : Fournisseur inaccessible"},
        {"translation_rate_limit_hint", "Limite de requêtes atteinte. Attendez quelques minutes ou changez de fournisseur."},
        {"bulk_err_phone_missing", "Numéro de téléphone manquant"},
        {"bulk_err_phone_invalid", "Numéro de téléphone non valide"},
        {"bulk_err_recipient_missing", "Aucun nom d'utilisateur ou numéro de téléphone spécifié"},
        {"bulk_err_draft_detected", "Brouillon préexistant détecté dans la zone de texte : envoi interrompu pour éviter tout envoi erroné"},
        {"bulk_err_send_rejected", "Action d'envoi non acceptée par le client ou touche Entrée ignorée"},
        {"bulk_err_send_timeout", "Délai dépassé lors de l'attente de la confirmation d'envoi du client"},
        {"bulk_err_number_not_registered", "Numéro non enregistré sur WhatsApp"},
        {"bulk_err_user_not_found", "Utilisateur ou numéro introuvable sur Telegram"},
        {"bulk_status_stopping", "ArrÃªt en cours..."},
        {"bulk_status_cancelled", "Envoi interrompu par l'utilisateur."},
        {"bulk_status_interrupted", "Interrompu"},
        {"bulk_title_cancelled", "Envoi Interrompu"},
        {"bulk_status_completed", "TerminÃ©"},
        {"bulk_status_failed", "Erreur pendant l'envoi : {0}"},
        {"bulk_csv_delimiter_label", "Séparateur CSV :"},
        {"bulk_csv_delimiter_auto", "Détection automatique"},
        {"bulk_csv_delimiter_comma", "Virgule (,)"},
        {"bulk_csv_delimiter_semicolon", "Point-virgule (;)"},
        {"bulk_csv_delimiter_tab", "Tabulation (\t)"},
        {"bulk_csv_ambiguous_title", "Sélectionner le séparateur CSV"},
        {"bulk_csv_ambiguous_message", "Le séparateur CSV dans '{file}' est ambigu. Veuillez sélectionner le séparateur à utiliser pour analyser les colonnes :"},
        {"bulk_csv_candidate_columns", "{cols} colonnes détectées"},
        {"bulk_csv_preview_label", "Aperçu des colonnes (première ligne) :"}
    }


    ''' <summary>Dizionario di localizzazione nativa per l'interfaccia in lingua Spagnola.</summary>
    Public Shared ReadOnly EsStrings As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
        {"settings", "Ajustes"},
        {"theme", "Tema"},
        {"system", "Sistema"},
        {"light", "Claro"},
        {"dark", "Oscuro"},
        {"match_cohesive", "Haga coincidir este ajuste en sus aplicaciones para una apariencia coherente."},
        {"accent_color", "Color de acento"},
        {"manage_accounts", "Administrar Cuentas"},
        {"add_account", "Añadir cuenta"},
        {"add_whatsapp_account", "Añadir cuenta de WhatsApp"},
        {"add_telegram_account", "Añadir cuenta de Telegram"},
        {"add_openclaw_account", "Añadir cuenta de OpenClaw"},
        {"add_hermes_account", "Añadir cuenta de Hermes Agent"},
        {"add_discord_account", "Añadir cuenta de Discord"},
        {"openclaw_server_url", "URL Gateway / Tailscale:"},
        {"openclaw_auth_token", "Token de Autenticación Gateway:"},
        {"test_connection", "Probar Conexión"},
        {"connection_testing", "Comprobando..."},
        {"connection_success", "✓ En línea"},
        {"connection_failed", "✗ No accesible"},
        {"connection_tls_error", "✗ Error de certificado SSL/TLS"},
        {"connection_auth_failed", "⚠ Error de autenticación"},
        {"connection_service_error", "✗ Error del servicio (HTTP {code})"},
        {"connection_timeout", "✗ Tiempo de espera agotado"},
        {"connection_tooltip_online", "Conexión correcta (HTTP {code}) mediante {endpoint}."},
        {"connection_tooltip_auth_failed", "Autenticación rechazada (HTTP {code}) en {endpoint}. Comprueba tu token de autenticación o clave API."},
        {"connection_tooltip_service_error", "Servidor accesible en {endpoint}, pero el servicio devolvió HTTP {code}."},
        {"connection_tooltip_timeout", "La conexión con {endpoint} agotó el tiempo de espera tras {seconds}s."},
        {"connection_tooltip_unreachable", "No se puede acceder a {endpoint}: {error}"},
        {"openclaw_insecure_tls", "Omitir la verificación del certificado SSL/TLS (no seguro)"},
        {"select_platform", "Seleccionar plataforma"},
        {"always_show_tab_bar", "Mostrar siempre la barra de pestañas"},
        {"updates", "Actualizaciones"},
        {"check_updates_launch", "Buscar actualizaciones al iniciar"},
        {"check_now", "Comprobar ahora"},
        {"devtools", "Herramientas de desarrollo"},
        {"debug_active_tab", "Depurar pestaña activa"},
        {"delete_account_title", "Eliminar Cuenta"},
        {"delete_account_confirm", "¿Eliminar ""{name}""? Todos los datos de esta cuenta se eliminarán."},
        {"delete_account_last", "No puede eliminar la única cuenta activa."},
        {"cancel", "Cancelar"},
        {"delete", "Eliminar"},
        {"rename", "Renombrar"},
        {"account_switch_error", "Error al cambiar de cuenta: "},
        {"dialog_title_error", "Error"},
        {"language", "Idioma"},
        {"translate_to_lang", "Traducir a {lang}"},
        {"translate_all_messages", "Traducir todos los mensajes"},
        {"toggle_window", "Mostrar/Ocultar ventana"},
        {"exit", "Salir"},
        {"translate_message_button", "Botón de traducción de mensaje"},
        {"keep_app_in_english", "Mantener la interfaz en inglés"},
        {"full_page_translation", "Traducir toda la página"},
        {"show_translate_all_messages_button", "Botón de traducir todos los mensajes en la barra"},
        {"reload_active_tab", "Recargar pestaña activa"},
        {"use_beta_channel", "Usar canal de actualizaciones beta"},
        {"notifications", "Notificaciones"},
        {"show_message_popup", "Mostrar ventana emergente de mensaje"},
        {"popup_new_message", "Nuevo mensaje recibido"},
        {"popup_unread_messages", "{count} mensajes no leídos"},
        {"popup_image_message", "Envió una imagen"},
        {"settings_cat_general", "General"},
        {"settings_cat_accounts", "Cuentas"},
        {"settings_cat_translation", "Traducción"},
        {"settings_cat_network", "Red y Tailscale"},
        {"settings_cat_css", "Apariencia y CSS"},
        {"settings_cat_storage", "Almacenamiento y Rendimiento"},
        {"settings_cat_about", "Acerca de y Actualizaciones"},
        {"settings_sub_general", "Tema, idioma, notificaciones y corrector ortográfico"},
        {"settings_sub_accounts", "Administrar plataformas de mensajería, pasarelas y credenciales"},
        {"settings_sub_translation", "Opciones de traducción y configuración de proveedores de IA"},
        {"settings_sub_network", "Conectividad Tailnet integrada y almacenamiento local de perfiles"},
        {"settings_sub_css", "Reglas CSS personalizadas y ajustes preestablecidos para chats web"},
        {"settings_sub_storage", "Suspensión de pestañas inactivas, límites de caché de disco y limpieza"},
        {"settings_sub_about", "Detalles de la versión, canales de actualización y diagnóstico"},
        {"tsnet_section_title", "Tailscale Integrado (tsnet)"},
        {"tsnet_section_desc", "Permite conectarse a nodos Tailnet privados (*.ts.net o 100.x.y.z) de forma 100% portátil sin instalar Tailscale."},
        {"tsnet_authkey_label", "AuthKey (opcional):"},
        {"tsnet_authkey_tooltip", "Clave tskey-auth-... para el registro automático del nodo sin inicio de sesión en el navegador"},
        {"account_use_tailscale", "Usar nodo Tailscale integrado (tsnet portátil)"},
        {"account_insecure_tls", "Omitir verificación del certificado SSL/TLS (no seguro)"},
        {"accounts_count_info", "Cuentas configuradas: {count} de {max}"},
        {"max_accounts_reached", "Límite máximo de {max} cuentas alcanzado."},
        {"max_accounts_downgrade_notice", "Aviso de reducción: tiene {count} cuentas activas, superando el límite máximo de {max}. Las cuentas existentes se mantienen operativas, pero no se pueden añadir nuevas cuentas hasta que esté por debajo del límite."},
        {"accounts_downgrade_blocked", "No se puede añadir una cuenta: tiene {count} cuentas configuradas para un límite de {max}. Elimine una o más cuentas o aumente el límite para añadir más."},
        {"max_accounts", "Cuentas máximas:"},
        {"about", "Acerca de"},
        {"about_title", "Acerca de HidaChat"},
        {"app_description", "Cliente de escritorio multicuenta ligero y portátil para Windows (WhatsApp, Telegram, OpenClaw, Hermes)."},
        {"author", "Autor"},
        {"release_date", "Fecha de lanzamiento"},
        {"license", "Licencia"},
        {"runtime_environment", "Entorno y Framework"},
        {"portable_directory", "Ruta de datos portátil"},
        {"github_repository", "Repositorio de GitHub"},
        {"report_issue", "Informar de un problema"},
        {"view_releases", "Ver versiones"},
        {"bulk_sender", "Envío Masivo desde Excel / CSV"},
        {"custom_css", "CSS Personalizado"},
        {"enable_custom_css", "Habilitar reglas CSS personalizadas"},
        {"custom_css_placeholder", "/* Escriba o pegue aquí su CSS personalizado para WhatsApp y Telegram Web */"},
        {"apply_css", "Aplicar CSS"},
        {"css_applied", "¡CSS aplicado con éxito!"},
        {"css_preset_oled", "OLED Negro Puro"},
        {"css_preset_compact", "Diseño Compacto"},
        {"css_preset_font", "Fuente Moderna"},
        {"css_preset_reset", "Borrar"},
        {"contact_online", "En línea"},
        {"contact_typing", "escribiendo..."},
        {"spellchecker", "Corrector ortográfico"},
        {"enable_spellchecker", "Activar corrector ortográfico en los campos de entrada"},
        {"spellchecker_language", "Idioma del diccionario"},
        {"spellchecker_lang_auto", "Automática (seguir idioma de la app)"},
        {"spellchecker_restart_hint", "Los cambios se aplicarán al recargar las pestañas o reiniciar HidaChat."},
        {"dnd_mode", "Modo No Molestar"},
        {"dnd_enable", "Silenciar todas las notificaciones y sonidos"},
        {"dnd_duration", "Duración"},
        {"dnd_30m", "Durante 30 minutos"},
        {"dnd_1h", "Durante 1 hora"},
        {"dnd_2h", "Durante 2 horas"},
        {"dnd_8h", "Durante 8 horas"},
        {"dnd_indefinite", "Hasta que se desactive"},
        {"dnd_active_until", "No Molestar activo hasta las {time}"},
        {"dnd_active_indefinite", "No Molestar activo (indefinido)"},
        {"privacy_mode", "Modo Privacidad (Desenfoque)"},
        {"privacy_mode_enable_tooltip", "Activar Modo Privacidad / Desenfoque (Alt+P)"},
        {"privacy_mode_disable_tooltip", "Modo Privacidad activo — Haz clic o pulsa Alt+P para desactivar"},
        {"app_lock_section", "Seguridad y Bloqueo de App"},
        {"app_lock_enable", "Habilitar bloqueo de la aplicación (PIN / Contraseña maestra)"},
        {"app_lock_hint", "Protege HidaChat con un PIN o contraseña maestra al iniciar, tras inactividad o al instante con Ctrl+L."},
        {"app_lock_on_startup", "Bloquear automáticamente al iniciar"},
        {"app_lock_idle_timeout", "Bloqueo automático tras inactividad:"},
        {"app_lock_idle_never", "Nunca (solo manual)"},
        {"app_lock_idle_5m", "5 minutos"},
        {"app_lock_idle_15m", "15 minutos"},
        {"app_lock_idle_30m", "30 minutos"},
        {"app_lock_idle_60m", "60 minutos"},
        {"app_lock_current_pin", "PIN / Contraseña actual"},
        {"app_lock_new_pin", "Nuevo PIN / Contraseña (mín. 4 caracteres)"},
        {"app_lock_confirm_pin", "Confirmar PIN / Contraseña"},
        {"app_lock_save_pin_btn", "Guardar PIN / Contraseña"},
        {"app_lock_update_pin_btn", "Actualizar PIN / Contraseña"},
        {"app_lock_lock_now_btn", "Bloquear ahora (Ctrl+L)"},
        {"app_lock_status_disabled", "Deshabilitado"},
        {"app_lock_status_active", "Activo"},
        {"app_lock_status_pin_required", "PIN requerido"},
        {"app_lock_enter_current_to_disable", "Introduce tu PIN / contraseña actual para deshabilitar el bloqueo."},
        {"app_lock_wrong_current_pin", "El PIN / contraseña actual es incorrecto."},
        {"app_lock_pin_too_short", "El PIN / contraseña debe tener al menos 4 caracteres."},
        {"app_lock_pin_mismatch", "La confirmación del PIN / contraseña no coincide."},
        {"app_lock_pin_saved", "PIN / contraseña guardado. El bloqueo de la aplicación está activo."},
        {"app_lock_disabled_toast", "Bloqueo de la aplicación deshabilitado."},
        {"app_lock_tooltip", "Bloquear aplicación (Ctrl+L)"},
        {"app_lock_overlay_title", "HidaChat está bloqueado"},
        {"app_lock_overlay_subtitle", "Introduce tu PIN o contraseña maestra para desbloquear."},
        {"app_lock_unlock_btn", "Desbloquear"},
        {"app_lock_wrong_pin", "PIN o contraseña maestra incorrectos."},
        {"app_lock_cooldown_msg", "Demasiados intentos fallidos. Inténtalo de nuevo en {seconds}s."},
        {"update_insufficient_permissions", "No se puede actualizar automáticamente." & vbCrLf & "La aplicación no tiene permisos de escritura en la carpeta de instalación." & vbCrLf & vbCrLf & "Mueva la aplicación a una carpeta de usuario con permisos de escritura (ej. Documentos, Escritorio o unidad USB)." & vbCrLf & "Evite rutas protegidas del sistema como C:\Program Files / C:\Programmi (Archivos de programa)." & vbCrLf & vbCrLf & "Versión disponible: v{version}"},
        {"update_insufficient_permissions_title", "Permisos insuficientes"},
        {"update_missing_checksum", "No se puede verificar la integridad de la actualización." & vbCrLf & vbCrLf & "No se proporcionó una suma de comprobación criptográfica SHA-256 válida con esta versión en GitHub." & vbCrLf & vbCrLf & "La actualización se canceló por motivos de seguridad."},
        {"update_integrity_failed_title", "Error de Integridad de Actualización"},
        {"update_checksum_mismatch", "¡Error en la verificación de integridad!" & vbCrLf & vbCrLf & "La huella criptográfica SHA-256 del archivo de actualización descargado no coincide con la esperada:" & vbCrLf & vbCrLf & "Calculado: {computed}" & vbCrLf & "Esperado:  {expected}" & vbCrLf & vbCrLf & "La actualización se detuvo para garantizar la seguridad del sistema."},
        {"update_download_error", "Error al descargar la actualización o tiempo de espera agotado:" & vbCrLf & vbCrLf & "{error}"},
        {"update_download_error_title", "Error de Descarga de Actualización"},
        {"update_signature_invalid", "Falló la verificación de la firma digital en el ejecutable de actualización." & vbCrLf & vbCrLf & "La instalación se canceló por motivos de seguridad."},
        {"update_already_latest", "¡Ya tiene la versión más reciente (v{version})!"},
        {"update_already_latest_title", "Actualizado"},
        {"update_no_new_version", "La versión remota (v{remote}) es anterior o igual a la actual (v{current})."},
        {"update_no_new_version_title", "Actualización"},
        {"update_available_prompt", "¡Hay una nueva versión de HidaChat (v{version}) disponible!" & vbCrLf & vbCrLf & "¿Desea descargar e instalar la actualización ahora?"},
        {"update_available_title", "Actualización disponible"},
        {"update_install_error", "Ocurrió un error al instalar la actualización:" & vbCrLf & vbCrLf & "{error}"},
        {"update_install_error_title", "Error de actualización"},
        {"update_check_failed", "Error al comprobar actualizaciones:" & vbCrLf & vbCrLf & "{error}"},
        {"update_check_failed_network", "No se pudieron comprobar las actualizaciones. Compruebe su conexión a Internet o inténtelo de nuevo más tarde."},
        {"update_check_failed_network_detail", "No se pudieron comprobar las actualizaciones. Compruebe su conexión a Internet o inténtelo de nuevo más tarde." & vbCrLf & vbCrLf & "Detalles: {error}"},
        {"update_check_timeout", "La solicitud de comprobación de actualizaciones agotó el tiempo de espera. Compruebe su conexión a Internet e inténtelo de nuevo más tarde."},
        {"update_check_rate_limited", "Se superó el límite de solicitudes de la API de GitHub (HTTP {code}). Las comprobaciones sin autenticación están limitadas a 60 solicitudes por hora. Inténtelo de nuevo más tarde."},
        {"update_check_rate_limited_reset", "Se superó el límite de solicitudes de la API de GitHub (HTTP {code}). Las comprobaciones sin autenticación están limitadas a 60 solicitudes por hora. Inténtelo de nuevo después de las {resetTime}."},
        {"update_check_http_404", "No se encontró ninguna versión publicada en GitHub para el canal de actualización seleccionado (HTTP 404)."},
        {"update_check_http_error", "GitHub devolvió un error HTTP al comprobar las actualizaciones: HTTP {code} ({reason})."},
        {"update_check_failed_title", "Comprobación de actualizaciones"},
        {"update_no_asset", "No hay ningún paquete de actualización adjunto a la versión remota."},
        {"update_dialog_title", "Actualización de HidaChat"},
        {"update_already_in_progress", "Ya hay una actualización en curso para esta instalación. Espere a que finalice."},
        {"update_stage_downloading", "Descargando el paquete de actualización ({version})..."},
        {"update_stage_download_progress", "Descargados {downloadedMb} MB de {totalMb} MB ({percent}%)"},
        {"update_stage_verifying", "Verificando integridad SHA-256 y firma digital..."},
        {"update_stage_extracting", "Extrayendo archivos de actualización..."},
        {"update_stage_closing", "Cerrando HidaChat y preparando el reemplazo de archivos..."},
        {"update_stage_copying", "Aplicando la actualización y reemplazando archivos..."},
        {"update_stage_restarting", "Actualización completada. Reiniciando HidaChat..."},
        {"update_stage_backup", "Creando copia de seguridad de los archivos..."},
        {"update_stage_rollback", "Restaurando versión anterior desde la copia de seguridad..."},
        {"update_rollback_success", "Ocurrió un error al reemplazar los archivos. La versión anterior de HidaChat se ha restaurado correctamente:" & vbCrLf & vbCrLf & "{error}"},
        {"update_launcher_failed_title", "Error al Iniciar la Actualización"},
        {"update_launcher_failed_prompt", "No se pudo iniciar el proceso de actualización o el script de respaldo (por ejemplo, bloqueado por el antivirus, una directiva de seguridad o archivo faltante):" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "HidaChat ya cerró las sesiones activas para preparar la actualización y debe cerrarse ahora." & vbCrLf & vbCrLf & "¿Desea reiniciar HidaChat ahora?"},
        {"update_restart_failed", "No se pudo reiniciar HidaChat automáticamente:" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "Inicie HidaChat manualmente."},
        {"settings_corrupt_recovery_title", "Recuperación de Configuración"},
        {"settings_corrupt_recovered_msg", "El archivo de configuración 'settings.json' estaba dañado y se ha archivado como '{file}'." & vbCrLf & vbCrLf & "La configuración y las cuentas se han restaurado con éxito desde la última copia de seguridad (.bak) disponible."},
        {"settings_corrupt_reset_title", "Error de Configuración"},
        {"accounts_corrupt_title", "Error de Configuración de Cuentas"},
        {"accounts_corrupt_msg", "La configuración de cuentas en 'settings.json' está dañada o no es válida y no se pudo cargar." & vbCrLf & vbCrLf & "Se ha creado una copia de seguridad como '{file}'." & vbCrLf & vbCrLf & "Para proteger los perfiles y las sesiones de inicio de sesión existentes, se han deshabilitado el guardado automático y la limpieza de perfiles. Restaura o corrige el archivo manualmente."},
        {"settings_corrupt_reset_msg", "El archivo de configuración 'settings.json' estaba dañado y se ha archivado como '{file}'." & vbCrLf & vbCrLf & "No se pudo recuperar una copia de seguridad válida: la aplicación se ha iniciado con los ajustes predeterminados."},
        {"network_drive_warning_title", "Aviso de Unidad de Red"},
        {"network_drive_warning_msg", "HidaChat se está ejecutando desde una unidad de red ({path})." & vbCrLf & vbCrLf & "Advertencia: Microsoft WebView2 no admite el almacenamiento de perfiles de navegación en unidades de red o recursos compartidos SMB. Esto provoca con frecuencia que WhatsApp Web pierda la sesión o se desconecte al reiniciar." & vbCrLf & vbCrLf & "Se recomienda encarecidamente ejecutar HidaChat desde un disco local (ej. C:\HidaChat)."},
        {"network_drive_staging_info", "HidaChat se está ejecutando desde una unidad de red ({path})." & vbCrLf & vbCrLf & "El almacenamiento local de sesiones está ACTIVO: los datos de sesión se gestionan localmente y se sincronizan en la red al salir para evitar la pérdida de sesión de WebView2."},
        {"network_drive_section", "Unidades de Red"},
        {"enable_network_profile_staging", "Habilitar almacenamiento local para unidades de red"},
        {"enable_network_profile_staging_hint", "Mejora la estabilidad y evita que WhatsApp cierre la sesión al ejecutarse desde recursos de red (SMB/UNC)."},
        {"network_drive_session_conflict", "Advertencia: La cuenta '{name}' parece estar activa en otro equipo ({machine}). El uso simultáneo puede provocar desconexiones."},
        {"secret_decrypt_error_title", "Aviso de Descifrado de Credenciales"},
        {"secret_decrypt_error_msg", "No se pudo descifrar la clave Tailscale AuthKey almacenada: la carpeta de la aplicación se abrió en un equipo o perfil de usuario de Windows diferente (la protección DPAPI está vinculada al equipo/usuario local)." & vbCrLf & vbCrLf & "Para reactivar la integración con Tailscale, vuelva a introducir la AuthKey en Configuración."},
        {"folder_locked_title", "Carpeta de la Aplicación en Uso"},
        {"folder_locked_msg", "La carpeta de HidaChat está actualmente bloqueada y en uso por otra estación o proceso:" & vbCrLf & vbCrLf & "• Equipo: {machine}" & vbCrLf & "• Usuario: {user}" & vbCrLf & "• PID: {pid}" & vbCrLf & "• Iniciado: {time}" & vbCrLf & vbCrLf & "Para prevenir la corrupción de los perfiles WebView2 y las sesiones, no se permite ejecutar simultáneamente múltiples instancias desde la misma carpeta."},
        {"close", "Cerrar"},
        {"tab_hibernation_section", "Hibernación de Pestañas"},
        {"enable_tab_hibernation", "Habilitar hibernación de pestañas inactivas"},
        {"enable_tab_hibernation_hint", "Reduce el uso de memoria RAM suspendiendo las pestañas inactivas en segundo plano. Se reactivan al instante al seleccionarlas."},
        {"tab_hibernation_timeout", "Tiempo de inactividad:"},
        {"cache_section", "Caché y Almacenamiento"},
        {"disk_cache_limit", "Límite de caché en disco de Chromium:"},
        {"disk_cache_limit_hint", "Limita el espacio en disco utilizado por la caché HTTP de Chromium por perfil (se aplica al recargar la pestaña)."},
        {"optimize_storage_btn", "Optimizar espacio (En caliente)"},
        {"optimize_storage_hint", "Realiza una compactación en caliente de la caché HTTP y Service Workers para los perfiles activos, sin cerrar sesión."},
        {"optimize_storage_success_title", "Espacio Optimizado"},
        {"optimize_storage_success_msg", "¡Compactación en caliente completada con éxito! Caché HTTP y Service Workers compactados preservando las credenciales de inicio de sesión."},
        {"smart_clean_cache_btn", "Limpiar caché (mantener sesión)"},
        {"smart_clean_cache_hint", "Elimina archivos temporales, caché HTTP, shaders y GPU sin cerrar sesión (cookies, sesiones e IndexedDB permanecen intactos)."},
        {"smart_clean_cache_confirm_title", "Limpieza de Caché"},
        {"smart_clean_cache_confirm_msg", "¿Desea limpiar los archivos temporales y las cachés del navegador para todas las cuentas? Las sesiones y credenciales se conservarán."},
        {"smart_clean_cache_success_title", "Caché Limpiada"},
        {"smart_clean_cache_success_msg", "¡Limpieza de caché completada con éxito! Las sesiones de cuenta se han conservado."},
        {"account_clean_cache", "Limpiar caché de la cuenta"},
        {"account_mute_tab", "Silenciar pestaña"},
        {"account_unmute_tab", "Activar sonido de pestaña"},
        {"account_copy_link", "Copiar enlace de chat / URL"},
        {"chat_link_copied", "¡Enlace copiado al portapapeles!"},
        {"media_playing_tooltip", "Reproduciendo audio (clic para silenciar)"},
        {"media_muted_tooltip", "Sonido silenciado (clic para reactivar)"},
        {"mute_active_tab_tooltip", "Silenciar/Activar sonido de pestaña activa (Ctrl+M)"},
        {"copy_chat_link_tooltip", "Copiar enlace de chat / URL activo"},
        {"hibernated_badge_tooltip", "Pestaña hibernada (se reactiva automáticamente al hacer clic)"},
        {"account_repair_tab", "Reparar pestaña (restablecer base de datos)"},
        {"account_move_left", "Mover a la izquierda"},
        {"account_move_right", "Mover a la derecha"},
        {"account_move_up", "Subir"},
        {"account_move_down", "Bajar"},
        {"account_repair_confirm_title", "Reparar Pestaña"},
        {"account_repair_confirm_msg", "Esta operación restablecerá la base de datos local y la caché de los service workers de la pestaña, y luego recargará la página para solucionar pantallas blancas. ¿Continuar?"},
        {"account_repair_success_title", "Reparación Completada"},
        {"account_repair_success_msg", "El almacenamiento de la pestaña se ha reparado y la página se ha recargado."},
        {"shutdown_dialog_title", "Cerrando HidaChat"},
        {"shutdown_dialog_header", "Guardando datos y cerrando..."},
        {"shutdown_stage_settings", "Guardando ajustes y preferencias de cuentas..."},
        {"shutdown_stage_webviews", "Cierre controlado de los procesos de navegación..."},
        {"shutdown_stage_network_sync", "Sincronizando perfiles y chats en la red..."},
        {"shutdown_stage_tsnet", "Deteniendo proxy de red y liberando bloqueos..."},
        {"shutdown_stage_complete", "Finalizando y cerrando..."},
        {"tailscale_dialog_title", "Estado de la conexión Tailscale"},
        {"tailscale_dialog_header", "No se puede cargar {platform}: {name}"},
        {"tailscale_error_tsnet_needs_login", "El nodo Tailscale integrado requiere autenticación. Inicie sesión para conectarse a su Tailnet y acceder al servicio."},
        {"tailscale_error_tsnet_stopped", "El servicio Tailscale integrado (tsnet) no se está ejecutando o no pudo iniciarse."},
        {"tailscale_error_node_unreachable", "La conexión Tailscale está activa, pero el host remoto '{host}' no es accesible o está apagado. Compruebe que el dispositivo remoto esté encendido y conectado a su Tailnet."},
        {"tailscale_error_client_disconnected", "El cliente Tailscale no está activo o desconectado en este equipo. Inicie y conecte Tailscale, y luego vuelva a intentarlo."},
        {"tailscale_error_generic_failure", "No se puede acceder al servidor '{host}'. Se produjo un error de red o de tiempo de espera."},
        {"tailscale_error_tls_failure", "El host remoto '{host}' presentó un certificado SSL/TLS no confiable, caducado o no válido. La verificación estándar de certificados HTTPS impidió una conexión no segura."},
        {"tailscale_btn_retry", "Reintentar"},
        {"tailscale_btn_login", "Iniciar sesión en Tailscale"},
        {"tailscale_btn_settings", "Abrir Ajustes"},
        {"tailscale_btn_close", "Cerrar"},
        {"agent_offline_banner_title", "Agente sin conexión / Inaccesible"},
        {"agent_offline_banner_detail", "Tailscale está conectado, pero el servicio {platform} no responde en la URL del servidor configurada ({url})."},
        {"agent_offline_banner_detail_generic", "No se puede acceder a {platform} en la URL del servidor configurada ({url}). Compruebe la conexión o el estado de Tailscale e inténtelo de nuevo."},
        {"agent_offline_banner_btn_retry", "Reintentar conexión"},
        {"agent_offline_banner_btn_settings", "Ajustes de la cuenta"},
        {"agent_offline_banner_status_label", "URL configurada"},
        {"agent_offline_banner_hint", "Las ventanas emergentes automáticas están pausadas para esta pestaña. Pulse Reintentar conexión o Recargar (F5 / Ctrl+R) para comprobar de nuevo."},
        {"storage_recovery_dialog_title", "Recuperación de integridad de almacenamiento"},
        {"storage_recovery_dialog_header", "Reparando almacenamiento local y base de datos..."},
        {"storage_recovery_stage_checking", "Comprobando la integridad de IndexedDB y almacenamiento para {account}..."},
        {"storage_recovery_stage_detected", "Corrupción de almacenamiento detectada para {account}. Reconstruyendo base de datos..."},
        {"storage_recovery_stage_repairing", "Limpiando cachés corruptas de IndexedDB/ServiceWorker (sesiones preservadas)..."},
        {"storage_recovery_stage_reloading", "Recargando vista web e inicializando base de datos limpia..."},
        {"storage_recovery_stage_completed", "¡Recuperación de almacenamiento completada con éxito!"},
        {"whatsapp_storage_recovery_confirm_title", "Problema detectado en la base de datos de WhatsApp"},
        {"whatsapp_storage_recovery_confirm_msg", "HidaChat ha detectado un error en la base de datos local para '{account}' ({platform})." & vbCrLf & vbCrLf & "Restablecer IndexedDB borrará las claves locales de sesión de WhatsApp y requerirá volver a escanear el código QR." & vbCrLf & vbCrLf & "¿Deseas restablecer la base de datos local ahora? Elige No para conservar intactos los datos de tu sesión actual."},
        {"shutdown_block_reason", "Cerrando sesiones de chat y guardando las bases de datos locales..."},
        {"shutdown_stage_saving_account", "Guardando {account} en la carpeta de red..."},
        {"shutdown_stage_network_retry", "Red interrumpida ({account}) — datos en caché local, reintentando en 1s (#{attempt})..."},
        {"shutdown_cancel_network_wait", "Mantener en caché local y salir"},
        {"share_whatsapp_across_pcs_label", "Compartir sesión de WhatsApp entre PCs (Roaming Portátil)"},
        {"share_whatsapp_across_pcs_hint", "Un solo inicio de sesión de WhatsApp funciona en todos los PCs que usan esta carpeta de red. Limpia automáticamente las cookies DPAPI al cambiar de PC y guarda WhatsApp primero al salir."},
        {"translation_privacy_title", "Aviso de Privacidad y Traducción"},
        {"translation_privacy_header", "Autorizar Traducción de Mensajes"},
        {"translation_privacy_body", "Para traducir los mensajes del chat que aún no están en la caché local, su texto se enviará al proveedor configurado ({provider})." & vbLf & vbLf & "Los proveedores en la nube (como Google Translate) transmiten el contenido a servidores remotos. También puedes configurar un proveedor local o autoalojado (LibreTranslate, Ollama, LM Studio) en Ajustes para mantener los datos en tu equipo." & vbLf & vbLf & "¿Deseas autorizar la traducción de mensajes?"},
        {"translation_privacy_allow", "Permitir y Activar"},
        {"translation_privacy_settings", "Configurar Proveedor..."},
        {"translation_consent_declined", "Traducción cancelada: se requiere consentimiento"},
        {"translation_provider", "Proveedor de Traducción"},
        {"translation_privacy_consent_checkbox", "Doy mi consentimiento para enviar el texto de los mensajes al proveedor seleccionado"},
        {"translation_url", "URL del Endpoint:"},
        {"translation_model", "Nombre del Modelo:"},
        {"translation_api_key", "Clave API (opcional):"},
        {"translation_test_btn", "Probar Conexión"},
        {"translation_test_success", "✓ Conectado con éxito ({latency} ms)"},
        {"translation_test_failure", "✗ Error de conexión: {error}"},
        {"translation_provider_unreachable", "Traducción fallida: Proveedor no disponible"},
        {"translation_rate_limit_hint", "Límite de solicitudes alcanzado. Espere unos minutos o cambie de proveedor."},
        {"bulk_err_phone_missing", "Número de teléfono faltante"},
        {"bulk_err_phone_invalid", "Número de teléfono no válido"},
        {"bulk_err_recipient_missing", "No se especificó nombre de usuario ni número de teléfono"},
        {"bulk_err_draft_detected", "Borrador preexistente detectado en el campo de texto: envío bloqueado para prevenir envíos erróneos"},
        {"bulk_err_send_rejected", "Acción de envío no aceptada por el cliente o tecla Entrar ignorada"},
        {"bulk_err_send_timeout", "Tiempo de espera agotado aguardando confirmación de envío del cliente"},
        {"bulk_err_number_not_registered", "Número no registrado en WhatsApp"},
        {"bulk_err_user_not_found", "Usuario o número no encontrado en Telegram"},
        {"bulk_status_stopping", "Deteniendo envÃ­o..."},
        {"bulk_status_cancelled", "EnvÃ­o cancelado por el usuario."},
        {"bulk_status_interrupted", "Interrumpido"},
        {"bulk_title_cancelled", "EnvÃ­o Cancelado"},
        {"bulk_status_completed", "Completado"},
        {"bulk_status_failed", "Error durante el envÃ­o: {0}"},
        {"bulk_csv_delimiter_label", "Separador CSV:"},
        {"bulk_csv_delimiter_auto", "Detección automática"},
        {"bulk_csv_delimiter_comma", "Coma (,)"},
        {"bulk_csv_delimiter_semicolon", "Punto y coma (;)"},
        {"bulk_csv_delimiter_tab", "Tabulación (\t)"},
        {"bulk_csv_ambiguous_title", "Seleccionar separador CSV"},
        {"bulk_csv_ambiguous_message", "El separador CSV en '{file}' es ambiguo. Selecciona qué separador debe usarse para analizar las columnas:"},
        {"bulk_csv_candidate_columns", "{cols} columnas detectadas"},
        {"bulk_csv_preview_label", "Vista previa de columnas (primera fila):"}
    }


    ''' <summary>Dizionario di localizzazione nativa per l'interfaccia in lingua Tedesca.</summary>
    Public Shared ReadOnly DeStrings As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
        {"settings", "Einstellungen"},
        {"theme", "Design"},
        {"system", "System"},
        {"light", "Hell"},
        {"dark", "Dunkel"},
        {"match_cohesive", "Passen Sie diese Einstellung in Ihren Chat-Apps für ein einheitliches Erscheinungsbild an."},
        {"accent_color", "Akzentfarbe"},
        {"manage_accounts", "Konten verwalten"},
        {"add_account", "Konto hinzufügen"},
        {"add_whatsapp_account", "WhatsApp-Konto hinzufügen"},
        {"add_telegram_account", "Telegram-Konto hinzufügen"},
        {"add_openclaw_account", "OpenClaw-Konto hinzufügen"},
        {"add_hermes_account", "Hermes Agent-Konto hinzufügen"},
        {"add_discord_account", "Discord-Konto hinzufügen"},
        {"openclaw_server_url", "Gateway- / Tailscale-URL:"},
        {"openclaw_auth_token", "Gateway-Authentifizierungstoken:"},
        {"test_connection", "Verbindung testen"},
        {"connection_testing", "Prüfung läuft..."},
        {"connection_success", "✓ Online"},
        {"connection_failed", "✗ Nicht erreichbar"},
        {"connection_tls_error", "✗ SSL/TLS-Zertifikatsfehler"},
        {"connection_auth_failed", "⚠ Authentifizierung fehlgeschlagen"},
        {"connection_service_error", "✗ Dienstfehler (HTTP {code})"},
        {"connection_timeout", "✗ Zeitüberschreitung"},
        {"connection_tooltip_online", "Verbindung erfolgreich (HTTP {code}) über {endpoint}."},
        {"connection_tooltip_auth_failed", "Authentifizierung abgelehnt (HTTP {code}) unter {endpoint}. Prüfen Sie Ihr Auth-Token oder Ihren API-Key."},
        {"connection_tooltip_service_error", "Server unter {endpoint} erreichbar, aber der Dienst hat HTTP {code} zurückgegeben."},
        {"connection_tooltip_timeout", "Zeitüberschreitung bei der Verbindung zu {endpoint} nach {seconds}s."},
        {"connection_tooltip_unreachable", "Verbindung zu {endpoint} fehlgeschlagen: {error}"},
        {"openclaw_insecure_tls", "SSL/TLS-Zertifikatsüberprüfung umgehen (unsicher)"},
        {"select_platform", "Plattform auswählen"},
        {"always_show_tab_bar", "Registerkartenleiste immer anzeigen"},
        {"updates", "Aktualisierungen"},
        {"check_updates_launch", "Beim Start nach Aktualisierungen suchen"},
        {"check_now", "Jetzt prüfen"},
        {"devtools", "Entwicklertools"},
        {"debug_active_tab", "Aktiven Tab debuggen"},
        {"delete_account_title", "Konto löschen"},
        {"delete_account_confirm", """{name}"" löschen? Alle Daten dieses Kontos werden entfernt."},
        {"delete_account_last", "Sie können das einzige aktive Konto nicht löschen."},
        {"cancel", "Abbrechen"},
        {"delete", "Löschen"},
        {"rename", "Umbenennen"},
        {"account_switch_error", "Fehler beim Kontowechsel: "},
        {"dialog_title_error", "Fehler"},
        {"language", "Sprache"},
        {"translate_to_lang", "Auf {lang} übersetzen"},
        {"translate_all_messages", "Alle Nachrichten übersetzen"},
        {"toggle_window", "Fenster ein-/ausblenden"},
        {"exit", "Beenden"},
        {"translate_message_button", "Schaltfläche zur Nachrichtenübersetzung"},
        {"keep_app_in_english", "App-Oberfläche auf Englisch behalten"},
        {"full_page_translation", "Ganze Seite übersetzen"},
        {"show_translate_all_messages_button", "Schaltfläche 'Alle Nachrichten übersetzen' in Titelleiste"},
        {"reload_active_tab", "Aktiven Tab neu laden"},
        {"use_beta_channel", "Beta-Update-Kanal verwenden"},
        {"notifications", "Benachrichtigungen"},
        {"show_message_popup", "Nachrichten-Popup anzeigen"},
        {"popup_new_message", "Neue Nachricht erhalten"},
        {"popup_unread_messages", "{count} ungelesene Nachrichten"},
        {"popup_image_message", "Hat ein Bild gesendet"},
        {"settings_cat_general", "Allgemein"},
        {"settings_cat_accounts", "Konten"},
        {"settings_cat_translation", "Übersetzung"},
        {"settings_cat_network", "Netzwerk & Tailscale"},
        {"settings_cat_css", "Design & CSS"},
        {"settings_cat_storage", "Speicher & Leistung"},
        {"settings_cat_about", "Über & Updates"},
        {"settings_sub_general", "Design, Sprache, Benachrichtigungen und Rechtschreibprüfung"},
        {"settings_sub_accounts", "Messaging-Plattformen, Gateways und Anmeldedaten verwalten"},
        {"settings_sub_translation", "Übersetzungsoptionen und Multi-Provider-KI-Konfiguration"},
        {"settings_sub_network", "Integrierte Tailnet-Konnektivität und lokales Profil-Staging"},
        {"settings_sub_css", "Benutzerdefinierte CSS-Regeln und Anzeigevorlagen für Web-Chats"},
        {"settings_sub_storage", "Inaktive Tabs anhalten, Festplatten-Cache-Limits und Bereinigung"},
        {"settings_sub_about", "Versionsdetails, Update-Kanäle und Diagnose"},
        {"tsnet_section_title", "Integriertes Tailscale (tsnet)"},
        {"tsnet_section_desc", "Ermöglicht den 100% portablen Zugriff auf private Tailnet-Knoten (*.ts.net oder 100.x.y.z) ohne Installation von Tailscale unter Windows."},
        {"tsnet_authkey_label", "AuthKey (optional):"},
        {"tsnet_authkey_tooltip", "tskey-auth-... Schlüssel zur automatischen Knoten-Registrierung ohne Browser-Anmeldung"},
        {"account_use_tailscale", "Integrierten Tailscale-Knoten verwenden (tsnet portabel)"},
        {"account_insecure_tls", "SSL/TLS-Zertifikatsüberprüfung umgehen (unsicher)"},
        {"accounts_count_info", "Konfigurierte Konten: {count} von {max}"},
        {"max_accounts_reached", "Maximallimit von {max} Konten erreicht."},
        {"max_accounts_downgrade_notice", "Downgrade-Hinweis: Sie haben {count} aktive Konten und überschreiten das Limit von {max}. Vorhandene Konten bleiben erhalten und funktionsfähig, das Hinzufügen neuer Konten ist jedoch gesperrt, bis das Limit unterschritten wird."},
        {"accounts_downgrade_blocked", "Konto kann nicht hinzugefügt werden: Sie haben {count} konfigurierte Konten bei einem Limit von {max}. Entfernen Sie Konten oder erhöhen Sie das Limit, um weitere hinzuzufügen."},
        {"max_accounts", "Maximale Konten:"},
        {"about", "Über"},
        {"about_title", "Über HidaChat"},
        {"app_description", "Portabler, schlanker Multi-Account-Desktop-Client für Windows (WhatsApp, Telegram, OpenClaw, Hermes)."},
        {"author", "Autor"},
        {"release_date", "Veröffentlichungsdatum"},
        {"license", "Lizenz"},
        {"runtime_environment", "Umgebung und Framework"},
        {"portable_directory", "Portabler Datenpfad"},
        {"github_repository", "GitHub-Repository"},
        {"report_issue", "Problem melden"},
        {"view_releases", "Releases anzeigen"},
        {"bulk_sender", "Massenversand via Excel / CSV"},
        {"custom_css", "Benutzerdefiniertes CSS"},
        {"enable_custom_css", "Benutzerdefinierte CSS-Regeln aktivieren"},
        {"custom_css_placeholder", "/* Schreiben oder fügen Sie hier Ihr benutzerdefiniertes CSS für WhatsApp und Telegram Web ein */"},
        {"apply_css", "CSS anwenden"},
        {"css_applied", "CSS erfolgreich angewendet!"},
        {"css_preset_oled", "OLED Tiefschwarz"},
        {"css_preset_compact", "Kompaktes Layout"},
        {"css_preset_font", "Moderne Schriftart"},
        {"css_preset_reset", "Leeren"},
        {"contact_online", "Online"},
        {"contact_typing", "schreibt..."},
        {"spellchecker", "Rechtschreibprüfung"},
        {"enable_spellchecker", "Rechtschreibprüfung in Texteingabefeldern aktivieren"},
        {"spellchecker_language", "Wörterbuchsprache"},
        {"spellchecker_lang_auto", "Automatisch (App-Sprache folgen)"},
        {"spellchecker_restart_hint", "Änderungen werden beim Neuladen der Registerkarten oder beim Neustart von HidaChat wirksam."},
        {"dnd_mode", "Nicht stören (Fokusmodus)"},
        {"dnd_enable", "Alle Benachrichtigungen und Töne stummschalten"},
        {"dnd_duration", "Dauer"},
        {"dnd_30m", "Für 30 Minuten"},
        {"dnd_1h", "Für 1 Stunde"},
        {"dnd_2h", "Für 2 Stunden"},
        {"dnd_8h", "Für 8 Stunden"},
        {"dnd_indefinite", "Bis zur Deaktivierung"},
        {"dnd_active_until", "Nicht stören aktiv bis {time}"},
        {"dnd_active_indefinite", "Nicht stören aktiv (unbegrenzt)"},
        {"privacy_mode", "Privatsphäre-Modus (Unschärfe)"},
        {"privacy_mode_enable_tooltip", "Privatsphäre-Modus / Unschärfe aktivieren (Alt+P)"},
        {"privacy_mode_disable_tooltip", "Privatsphäre-Modus aktiv — Klicken oder Alt+P drücken zum Deaktivieren"},
        {"app_lock_section", "Sicherheit & App-Sperre"},
        {"app_lock_enable", "App-Sperre aktivieren (PIN / Master-Passwort)"},
        {"app_lock_hint", "Schützen Sie HidaChat mit einer PIN oder einem Master-Passwort beim Start, nach Inaktivität oder sofort per Strg+L."},
        {"app_lock_on_startup", "Beim Start automatisch sperren"},
        {"app_lock_idle_timeout", "Automatisch sperren nach Inaktivität:"},
        {"app_lock_idle_never", "Nie (nur manuell)"},
        {"app_lock_idle_5m", "5 Minuten"},
        {"app_lock_idle_15m", "15 Minuten"},
        {"app_lock_idle_30m", "30 Minuten"},
        {"app_lock_idle_60m", "60 Minuten"},
        {"app_lock_current_pin", "Aktuelle PIN / Passwort"},
        {"app_lock_new_pin", "Neue PIN / Passwort (mind. 4 Zeichen)"},
        {"app_lock_confirm_pin", "PIN / Passwort bestätigen"},
        {"app_lock_save_pin_btn", "PIN / Passwort speichern"},
        {"app_lock_update_pin_btn", "PIN / Passwort aktualisieren"},
        {"app_lock_lock_now_btn", "Jetzt sperren (Strg+L)"},
        {"app_lock_status_disabled", "Deaktiviert"},
        {"app_lock_status_active", "Aktiv"},
        {"app_lock_status_pin_required", "PIN erforderlich"},
        {"app_lock_enter_current_to_disable", "Geben Sie Ihre aktuelle PIN / Ihr Passwort ein, um die App-Sperre zu deaktivieren."},
        {"app_lock_wrong_current_pin", "Die aktuelle PIN / das Passwort ist falsch."},
        {"app_lock_pin_too_short", "PIN / Passwort muss mindestens 4 Zeichen lang sein."},
        {"app_lock_pin_mismatch", "Die PIN- / Passwortbestätigung stimmt nicht überein."},
        {"app_lock_pin_saved", "PIN / Passwort gespeichert. Die App-Sperre ist jetzt aktiv."},
        {"app_lock_disabled_toast", "App-Sperre deaktiviert."},
        {"app_lock_tooltip", "App sperren (Strg+L)"},
        {"app_lock_overlay_title", "HidaChat ist gesperrt"},
        {"app_lock_overlay_subtitle", "Geben Sie Ihre PIN oder Ihr Master-Passwort ein, um zu entsperren."},
        {"app_lock_unlock_btn", "Entsperren"},
        {"app_lock_wrong_pin", "Falsche PIN oder falsches Master-Passwort."},
        {"app_lock_cooldown_msg", "Zu viele Fehlversuche. Erneut versuchen in {seconds}s."},
        {"update_insufficient_permissions", "Automatisches Update nicht möglich." & vbCrLf & "Die Anwendung hat keine Schreibrechte im Installationsordner." & vbCrLf & vbCrLf & "Bitte verschieben Sie die Anwendung in einen beschreibbaren Benutzerordner (z. B. Dokumente, Desktop oder USB-Stick)." & vbCrLf & "Vermeiden Sie geschützte Systempfade wie C:\Program Files / C:\Programmi (Programme)." & vbCrLf & vbCrLf & "Verfügbare Version: v{version}"},
        {"update_insufficient_permissions_title", "Unzureichende Berechtigungen"},
        {"update_missing_checksum", "Integrität des Updates kann nicht überprüft werden." & vbCrLf & vbCrLf & "Für diese Version auf GitHub wurde keine gültige kryptografische SHA-256-Prüfsumme bereitgestellt." & vbCrLf & vbCrLf & "Das Update wurde aus Sicherheitsgründen abgebrochen."},
        {"update_integrity_failed_title", "Update-Integritätsfehler"},
        {"update_checksum_mismatch", "Überprüfung der Integrität fehlgeschlagen!" & vbCrLf & vbCrLf & "Die kryptografische SHA-256-Prüfsumme der heruntergeladenen Update-Datei stimmt nicht mit dem erwarteten Wert überein:" & vbCrLf & vbCrLf & "Berechnet: {computed}" & vbCrLf & "Erwartet:   {expected}" & vbCrLf & vbCrLf & "Das Update wurde abgebrochen, um die Systemsicherheit zu gewährleisten."},
        {"update_download_error", "Update-Download fehlgeschlagen oder Zeitüberschreitung:" & vbCrLf & vbCrLf & "{error}"},
        {"update_download_error_title", "Fehler beim Herunterladen des Updates"},
        {"update_signature_invalid", "Überprüfung der digitalen Signatur der Update-Ausführungsdatei fehlgeschlagen." & vbCrLf & vbCrLf & "Die Installation wurde aus Sicherheitsgründen abgebrochen."},
        {"update_already_latest", "Sie haben bereits die neueste Version (v{version})!"},
        {"update_already_latest_title", "Auf dem neuesten Stand"},
        {"update_no_new_version", "Die Remote-Version (v{remote}) ist älter oder gleich der aktuellen Version (v{current})."},
        {"update_no_new_version_title", "Aktualisierung"},
        {"update_available_prompt", "Eine neue Version von HidaChat (v{version}) ist verfügbar!" & vbCrLf & vbCrLf & "Möchten Sie das Update jetzt herunterladen und installieren?"},
        {"update_available_title", "Update verfügbar"},
        {"update_install_error", "Beim Installieren des Updates ist ein Fehler aufgetreten:" & vbCrLf & vbCrLf & "{error}"},
        {"update_install_error_title", "Update-Fehler"},
        {"update_check_failed", "Fehler beim Prüfen auf Updates:" & vbCrLf & vbCrLf & "{error}"},
        {"update_check_failed_network", "Updates konnten nicht geprüft werden. Bitte überprüfen Sie Ihre Internetverbindung oder versuchen Sie es später erneut."},
        {"update_check_failed_network_detail", "Updates konnten nicht geprüft werden. Bitte überprüfen Sie Ihre Internetverbindung oder versuchen Sie es später erneut." & vbCrLf & vbCrLf & "Details: {error}"},
        {"update_check_timeout", "Zeitüberschreitung bei der Update-Prüfung. Bitte überprüfen Sie Ihre Internetverbindung und versuchen Sie es später erneut."},
        {"update_check_rate_limited", "Das Ratenlimit der GitHub-API wurde überschritten (HTTP {code}). Nicht authentifizierte Update-Prüfungen sind auf 60 Anfragen pro Stunde begrenzt. Bitte versuchen Sie es später erneut."},
        {"update_check_rate_limited_reset", "Das Ratenlimit der GitHub-API wurde überschritten (HTTP {code}). Nicht authentifizierte Update-Prüfungen sind auf 60 Anfragen pro Stunde begrenzt. Bitte versuchen Sie es nach {resetTime} erneut."},
        {"update_check_http_404", "Für den ausgewählten Update-Kanal wurde auf GitHub kein veröffentlichtes Release gefunden (HTTP 404)."},
        {"update_check_http_error", "GitHub hat bei der Update-Prüfung einen HTTP-Fehler zurückgegeben: HTTP {code} ({reason})."},
        {"update_check_failed_title", "Update-Prüfung"},
        {"update_no_asset", "Dem Remote-Release ist kein Update-Paket beigefügt."},
        {"update_dialog_title", "HidaChat-Aktualisierung"},
        {"update_already_in_progress", "Für diese Installation wird bereits ein Update ausgeführt. Bitte warten Sie, bis es abgeschlossen ist."},
        {"update_stage_downloading", "Update-Paket wird heruntergeladen ({version})..."},
        {"update_stage_download_progress", "{downloadedMb} MB von {totalMb} MB heruntergeladen ({percent}%)"},
        {"update_stage_verifying", "Kryptografische SHA-256-Integrität und digitale Signatur werden überprüft..."},
        {"update_stage_extracting", "Update-Dateien werden extrahiert..."},
        {"update_stage_closing", "HidaChat wird geschlossen und das Ersetzen der Dateien vorbereitet..."},
        {"update_stage_copying", "Update wird angewendet und Dateien werden ersetzt..."},
        {"update_stage_restarting", "Update abgeschlossen. HidaChat wird neu gestartet..."},
        {"update_stage_backup", "Sicherheits-Backup der Programmdateien wird erstellt..."},
        {"update_stage_rollback", "Vorherige Version wird aus dem Backup wiederhergestellt..."},
        {"update_rollback_success", "Beim Ersetzen der Dateien ist ein Fehler aufgetreten. Die vorherige Version von HidaChat wurde erfolgreich wiederhergestellt:" & vbCrLf & vbCrLf & "{error}"},
        {"update_launcher_failed_title", "Update-Start Fehlgeschlagen"},
        {"update_launcher_failed_prompt", "Der Update-Prozess oder das Fallback-Skript konnte nicht gestartet werden (z. B. durch Antivirus, Sicherheitsrichtlinien blockiert oder fehlende Datei):" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "HidaChat hat aktive Sitzungen zur Vorbereitung des Updates bereits geschlossen und muss jetzt beendet werden." & vbCrLf & vbCrLf & "Möchten Sie HidaChat jetzt neu starten?"},
        {"update_restart_failed", "HidaChat konnte nicht automatisch neu gestartet werden:" & vbCrLf & vbCrLf & "{error}" & vbCrLf & vbCrLf & "Bitte starten Sie HidaChat manuell."},
        {"settings_corrupt_recovery_title", "Wiederherstellung der Einstellungen"},
        {"settings_corrupt_recovered_msg", "Die Konfigurationsdatei 'settings.json' war beschädigt und wurde als '{file}' archiviert." & vbCrLf & vbCrLf & "Einstellungen und Konten wurden erfolgreich aus der letzten verfügbaren Sicherung (.bak) wiederhergestellt."},
        {"settings_corrupt_reset_title", "Konfigurationsfehler"},
        {"accounts_corrupt_title", "Kontokonfigurationsfehler"},
        {"accounts_corrupt_msg", "Die Kontokonfiguration in 'settings.json' ist beschädigt oder ungültig und konnte nicht geladen werden." & vbCrLf & vbCrLf & "Eine Sicherheitskopie wurde als '{file}' erstellt." & vbCrLf & vbCrLf & "Um bestehende Profile und Anmeldesitzungen zu schützen, wurden das automatische Speichern und die Profilbereinigung deaktiviert. Bitte stellen Sie die Datei manuell wieder her oder korrigieren Sie diese."},
        {"settings_corrupt_reset_msg", "Die Konfigurationsdatei 'settings.json' war beschädigt und wurde als '{file}' archiviert." & vbCrLf & vbCrLf & "Eine gültige Sicherung konnte nicht wiederhergestellt werden: Die Anwendung wurde mit Standardeinstellungen gestartet."},
        {"network_drive_warning_title", "Netzlaufwerk-Warnung"},
        {"network_drive_warning_msg", "HidaChat wird von einem Netzlaufwerk ausgeführt ({path})." & vbCrLf & vbCrLf & "Warnung: Microsoft WebView2 unterstützt das Speichern von Browserprofilen auf Netzlaufwerken oder SMB-Freigaben nicht. Dies führt häufig dazu, dass WhatsApp Web beim Neustart die Sitzung verliert oder getrennt wird." & vbCrLf & vbCrLf & "Es wird dringend empfohlen, HidaChat von einem lokalen Laufwerk auszuführen (z. B. C:\HidaChat)."},
        {"network_drive_staging_info", "HidaChat wird von einem Netzlaufwerk ausgeführt ({path})." & vbCrLf & vbCrLf & "Lokales Sitzungs-Staging ist AKTIV: Sitzungsdaten werden lokal verarbeitet und beim Beenden mit der Netzwerkfreigabe synchronisiert, um WebView2-Sitzungsverluste zu verhindern."},
        {"network_drive_section", "Netzlaufwerke"},
        {"enable_network_profile_staging", "Lokales Staging für Netzlaufwerke aktivieren"},
        {"enable_network_profile_staging_hint", "Verbessert die Sitzungsstabilität und verhindert das Abmelden von WhatsApp bei Ausführung über Netzwerkfreigaben (SMB/UNC)."},
        {"network_drive_session_conflict", "Warnung: Konto '{name}' scheint auf einem anderen Computer ({machine}) aktiv zu sein. Die gleichzeitige Nutzung kann zu Abmeldungen führen."},
        {"secret_decrypt_error_title", "Warnung zur Entschlüsselung der Anmeldedaten"},
        {"secret_decrypt_error_msg", "Der gespeicherte Tailscale AuthKey konnte nicht entschlüsselt werden: Der Anwendungsordner wurde auf einem anderen Computer oder Windows-Benutzerprofil geöffnet (der DPAPI-Schutz ist an das lokale System/Benutzer gebunden)." & vbCrLf & vbCrLf & "Um die Tailscale-Integration erneut zu aktivieren, geben Sie den AuthKey bitte in den Einstellungen erneut ein."},
        {"folder_locked_title", "Anwendungsordner wird Bereits Verwendet"},
        {"folder_locked_msg", "Der HidaChat-Ordner ist derzeit gesperrt und wird von einem anderen Computer oder Prozess verwendet:" & vbCrLf & vbCrLf & "• Computer: {machine}" & vbCrLf & "• Benutzer: {user}" & vbCrLf & "• PID: {pid}" & vbCrLf & "• Gestartet am: {time}" & vbCrLf & vbCrLf & "Um eine Beschädigung der WebView2-Profile und Sitzungen zu verhindern, können nicht mehrere Instanzen gleichzeitig aus demselben Ordner ausgeführt werden."},
        {"close", "Schließen"},
        {"tab_hibernation_section", "Tab-Ruhezustand"},
        {"enable_tab_hibernation", "Ruhezustand für inaktive Tabs aktivieren"},
        {"enable_tab_hibernation_hint", "Reduziert den RAM-Verbrauch, indem inaktive Hintergrund-Tabs angehalten werden. Sie werden bei Auswahl sofort fortgesetzt."},
        {"tab_hibernation_timeout", "Inaktivitätszeit:"},
        {"cache_section", "Cache & Speicher"},
        {"disk_cache_limit", "Chromium-Festplatten-Cache-Limit:"},
        {"disk_cache_limit_hint", "Begrenzt den Festplattenspeicher des Chromium-HTTP-Cache pro Profil (wird beim Neuladen angewendet)."},
        {"optimize_storage_btn", "Speicher optimieren (Live)"},
        {"optimize_storage_hint", "Führt eine Live-Kompaktierung des HTTP-Caches und der Service Worker für aktive Profile durch, ohne Konten abzumelden."},
        {"optimize_storage_success_title", "Speicher Optimiert"},
        {"optimize_storage_success_msg", "Live-Kompaktierung erfolgreich abgeschlossen! HTTP-Cache und Service Worker wurden kompaktiert, Zugangsdaten blieben unberührt."},
        {"smart_clean_cache_btn", "Cache leeren (Login behalten)"},
        {"smart_clean_cache_hint", "Löscht temporäre Dateien, HTTP-Cache, Shader und GPU-Cache, ohne Konten abzumelden (Cookies, Sitzungen und IndexedDB bleiben intakt)."},
        {"smart_clean_cache_confirm_title", "Cache-Bereinigung"},
        {"smart_clean_cache_confirm_msg", "Möchten Sie temporäre Dateien und Browser-Caches für alle Konten bereinigen? Anmeldesitzungen und Anmeldedaten bleiben erhalten."},
        {"smart_clean_cache_success_title", "Cache Bereinigt"},
        {"smart_clean_cache_success_msg", "Cache-Bereinigung erfolgreich abgeschlossen! Kontositzungen wurden beibehalten."},
        {"account_clean_cache", "Kontocache leeren"},
        {"account_mute_tab", "Tab stummschalten"},
        {"account_unmute_tab", "Tab-Stummschaltung aufheben"},
        {"account_copy_link", "Chat-Link / URL kopieren"},
        {"chat_link_copied", "Link in die Zwischenablage kopiert!"},
        {"media_playing_tooltip", "Audio wird wiedergegeben (Klicken zum Stummschalten)"},
        {"media_muted_tooltip", "Audio stummgeschaltet (Klicken zum Aufheben)"},
        {"mute_active_tab_tooltip", "Aktiven Tab stummschalten/aktivieren (Ctrl+M)"},
        {"copy_chat_link_tooltip", "Aktiven Chat-Link / URL kopieren"},
        {"hibernated_badge_tooltip", "Tab im Ruhezustand (wird beim Klicken automatisch fortgesetzt)"},
        {"account_repair_tab", "Tab reparieren (beschädigte Datenbank zurücksetzen)"},
        {"account_move_left", "Nach links verschieben"},
        {"account_move_right", "Nach rechts verschieben"},
        {"account_move_up", "Nach oben verschieben"},
        {"account_move_down", "Nach unten verschieben"},
        {"account_repair_confirm_title", "Tab Reparieren"},
        {"account_repair_confirm_msg", "Dadurch werden die lokale Datenbank und der Service-Worker-Cache des Tabs zurückgesetzt und die Seite neu geladen, um weiße Seiten zu beheben. Fortfahren?"},
        {"account_repair_success_title", "Reparatur Abgeschlossen"},
        {"account_repair_success_msg", "Der Tab-Speicher wurde repariert und die Seite wurde neu geladen."},
        {"shutdown_dialog_title", "HidaChat wird beendet"},
        {"shutdown_dialog_header", "Daten werden gespeichert und beendet..."},
        {"shutdown_stage_settings", "Einstellungen und Kontokonfigurationen werden gespeichert..."},
        {"shutdown_stage_webviews", "Browser-Prozesse werden geordnet beendet..."},
        {"shutdown_stage_network_sync", "Profile und Chats werden mit Netzwerkfreigabe synchronisiert..."},
        {"shutdown_stage_tsnet", "Netzwerk-Proxy wird gestoppt und Sperren freigegeben..."},
        {"shutdown_stage_complete", "Abschluss und Beendigung..."},
        {"tailscale_dialog_title", "Tailscale-Verbindungsstatus"},
        {"tailscale_dialog_header", "{platform} kann nicht geladen werden: {name}"},
        {"tailscale_error_tsnet_needs_login", "Der integrierte Tailscale-Knoten erfordert eine Authentifizierung. Bitte melden Sie sich bei Ihrem Tailnet an, um auf den Dienst zuzugreifen."},
        {"tailscale_error_tsnet_stopped", "Der integrierte Tailscale-Dienst (tsnet) wird nicht ausgeführt oder konnte nicht gestartet werden."},
        {"tailscale_error_node_unreachable", "Die Tailscale-Verbindung ist aktiv, aber der Remote-Host '{host}' ist nicht erreichbar oder ausgeschaltet. Bitte überprüfen Sie, ob das Remote-Gerät eingeschaltet und mit Ihrem Tailnet verbunden ist."},
        {"tailscale_error_client_disconnected", "Der Tailscale-Client ist auf diesem Computer nicht aktiv oder getrennt. Bitte starten und verbinden Sie Tailscale und versuchen Sie es erneut."},
        {"tailscale_error_generic_failure", "Der Server '{host}' konnte nicht erreicht werden. Ein Netzwerk- oder Verbindungs-Timeout ist aufgetreten."},
        {"tailscale_error_tls_failure", "Der Remote-Host '{host}' hat ein nicht vertrauenswürdiges, abgelaufenes oder ungültiges SSL/TLS-Zertifikat vorgelegt. Die standardmäßige HTTPS-Zertifikatsüberprüfung hat eine unsichere Verbindung verhindert."},
        {"tailscale_btn_retry", "Wiederholen"},
        {"tailscale_btn_login", "Bei Tailscale anmelden"},
        {"tailscale_btn_settings", "Einstellungen öffnen"},
        {"tailscale_btn_close", "Schließen"},
        {"agent_offline_banner_title", "Agent offline / Nicht erreichbar"},
        {"agent_offline_banner_detail", "Tailscale ist verbunden, aber der {platform}-Dienst antwortet unter der konfigurierten Server-URL ({url}) nicht."},
        {"agent_offline_banner_detail_generic", "{platform} konnte unter der konfigurierten Server-URL ({url}) nicht erreicht werden. Überprüfen Sie die Verbindung oder den Tailscale-Status und versuchen Sie es erneut."},
        {"agent_offline_banner_btn_retry", "Verbindung wiederholen"},
        {"agent_offline_banner_btn_settings", "Kontoeinstellungen"},
        {"agent_offline_banner_status_label", "Konfigurierte URL"},
        {"agent_offline_banner_hint", "Automatische Verbindungs-Popups sind für diesen Tab pausiert. Klicken Sie auf Verbindung wiederholen oder Neu laden (F5 / Strg+R), um es erneut zu prüfen."},
        {"storage_recovery_dialog_title", "Wiederherstellung der Speicherintegrität"},
        {"storage_recovery_dialog_header", "Lokaler Speicher und Datenbank werden repariert..."},
        {"storage_recovery_stage_checking", "Überprüfung der IndexedDB- und Speicherintegrität für {account}..."},
        {"storage_recovery_stage_detected", "Speicherbeschädigung für {account} erkannt. Datenbank wird neu aufgebaut..."},
        {"storage_recovery_stage_repairing", "Bereinigung beschädigter IndexedDB/ServiceWorker-Caches (Sitzungen beibehalten)..."},
        {"storage_recovery_stage_reloading", "Webansicht wird neu geladen und saubere Datenbank initialisiert..."},
        {"storage_recovery_stage_completed", "Speicherwiederherstellung erfolgreich abgeschlossen!"},
        {"whatsapp_storage_recovery_confirm_title", "WhatsApp-Datenbankproblem erkannt"},
        {"whatsapp_storage_recovery_confirm_msg", "HidaChat hat einen lokalen Datenbankfehler für '{account}' ({platform}) erkannt." & vbCrLf & vbCrLf & "Das Zurücksetzen von IndexedDB löscht die lokalen WhatsApp-Sitzungsschlüssel und erfordert ein erneutes Scannen des QR-Codes." & vbCrLf & vbCrLf & "Möchten Sie die lokale Datenbank jetzt zurücksetzen? Wählen Sie Nein, um Ihre aktuellen Sitzungsdaten unverändert zu behalten."},
        {"shutdown_block_reason", "Chat-Sitzungen werden geschlossen und lokale Datenbanken gespeichert..."},
        {"shutdown_stage_saving_account", "{account} wird im Netzwerkordner gespeichert..."},
        {"shutdown_stage_network_retry", "Netzwerk unterbrochen ({account}) — Daten im lokalen Cache, neuer Versuch in 1s (#{attempt})..."},
        {"shutdown_cancel_network_wait", "Im lokalen Cache behalten & beenden"},
        {"share_whatsapp_across_pcs_label", "WhatsApp-Sitzung auf allen PCs teilen (Portables Roaming)"},
        {"share_whatsapp_across_pcs_hint", "Eine WhatsApp-Anmeldung funktioniert auf allen PCs mit diesem Netzwerkordner. Bereinigt DPAPI-Cookies beim PC-Wechsel automatisch und speichert WhatsApp beim Beenden zuerst."},
        {"translation_privacy_title", "Datenschutz- und Übersetzungshinweis"},
        {"translation_privacy_header", "Nachrichtenübersetzung autorisieren"},
        {"translation_privacy_body", "Um noch nicht lokal zwischengespeicherte Chatnachrichten zu übersetzen, wird der Text an den konfigurierten Übersetzungsdienst ({provider}) übertragen." & vbLf & vbLf & "Cloud-Dienste (wie Google Translate) übertragen Nachrichteninhalte an Remoteserver. Sie können in den Einstellungen auch einen lokalen oder selbstgehosteten Dienst (LibreTranslate, Ollama, LM Studio) einrichten, um Daten vollständig auf Ihrem PC zu behalten." & vbLf & vbLf & "Möchten Sie die Übersetzung autorisieren?"},
        {"translation_privacy_allow", "Zulassen und Aktivieren"},
        {"translation_privacy_settings", "Anbieter konfigurieren..."},
        {"translation_consent_declined", "Übersetzung abgebrochen: Einwilligung erforderlich"},
        {"translation_provider", "Übersetzungsanbieter"},
        {"translation_privacy_consent_checkbox", "Ich stimme der Übermittlung von Nachrichtentexten an den Übersetzungsanbieter zu"},
        {"translation_url", "Endpunkt-URL:"},
        {"translation_model", "Modellname:"},
        {"translation_api_key", "API-Schlüssel (optional):"},
        {"translation_test_btn", "Verbindung testen"},
        {"translation_test_success", "✓ Verbindung erfolgreich ({latency} ms)"},
        {"translation_test_failure", "✗ Verbindungsfehler: {error}"},
        {"translation_provider_unreachable", "Übersetzung fehlgeschlagen: Anbieter nicht erreichbar"},
        {"translation_rate_limit_hint", "Anfragelimit erreicht. Bitte einige Minuten warten oder Anbieter wechseln."},
        {"bulk_err_phone_missing", "Telefonnummer fehlt"},
        {"bulk_err_phone_invalid", "Ungültige Telefonnummer"},
        {"bulk_err_recipient_missing", "Kein Benutzername oder Telefonnummer angegeben"},
        {"bulk_err_draft_detected", "Bereits vorhandener Entwurf im Textfeld erkannt: Senden abgebrochen, um fehlerhaften Versand zu verhindern"},
        {"bulk_err_send_rejected", "Sendeaktion vom Client nicht akzeptiert oder Eingabetaste ignoriert"},
        {"bulk_err_send_timeout", "Zeitüberschreitung beim Warten auf die Sendebestätigung des Clients"},
        {"bulk_err_number_not_registered", "Nummer nicht bei WhatsApp registriert"},
        {"bulk_err_user_not_found", "Benutzer oder Nummer auf Telegram nicht gefunden"},
        {"bulk_status_stopping", "Wird gestoppt..."},
        {"bulk_status_cancelled", "Versand vom Benutzer abgebrochen."},
        {"bulk_status_interrupted", "Unterbrochen"},
        {"bulk_title_cancelled", "Versand Abgebrochen"},
        {"bulk_status_completed", "Abgeschlossen"},
        {"bulk_status_failed", "Fehler beim Senden: {0}"},
        {"bulk_csv_delimiter_label", "CSV-Trennzeichen:"},
        {"bulk_csv_delimiter_auto", "Automatisch erkennen"},
        {"bulk_csv_delimiter_comma", "Komma (,)"},
        {"bulk_csv_delimiter_semicolon", "Semikolon (;)"},
        {"bulk_csv_delimiter_tab", "Tabulator (\t)"},
        {"bulk_csv_ambiguous_title", "CSV-Trennzeichen wählen"},
        {"bulk_csv_ambiguous_message", "Das CSV-Trennzeichen in '{file}' ist mehrdeutig. Bitte wählen Sie aus, welches Trennzeichen zum Auslesen der Spalten verwendet werden soll:"},
        {"bulk_csv_candidate_columns", "{cols} Spalten erkannt"},
        {"bulk_csv_preview_label", "Spaltenvorschau (erste Zeile):"}
    }


    ''' <summary>
    ''' Restituisce la stringa localizzata per la chiave fornita, applicando eventuali argomenti di formattazione.
    ''' </summary>
    Public Function [Get](key As String, Optional args As Dictionary(Of String, String) = Nothing) As String
        Dim value As String = Nothing
        If Not _translations.TryGetValue(key, value) Then
            If Not EnStrings.TryGetValue(key, value) Then
                value = key
            End If
        End If

        If args IsNot Nothing Then
            For Each kvp In args
                value = value.Replace("{" & kvp.Key & "}", kvp.Value)
            Next
        End If
        Return value
    End Function

    ''' <summary>
    ''' Traduce una singola stringa di testo nella lingua di destinazione specificata con cache persistente su file.
    ''' </summary>
    Public Shared Async Function TranslateSingle(text As String, targetLang As String) As Task(Of String)
        Return Await TranslationCacheService.Instance.TranslateSingleAsync(text, targetLang)
    End Function

    ''' <summary>
    ''' Traduce un singolo testo restituendo il risultato dettagliato con eventuale messaggio d'errore (TODO #69).
    ''' </summary>
    Public Shared Async Function TranslateSingleDetailed(text As String, targetLang As String, Optional cancellationToken As CancellationToken = Nothing) As Task(Of TranslationResult)
        Return Await TranslationCacheService.Instance.TranslateSingleDetailedAsync(text, targetLang, cancellationToken)
    End Function

    ''' <summary>
    ''' Traduce una lista di testi in batch con cache persistente su file (inviando solo le stringhe non ancora in cache).
    ''' </summary>
    Public Shared Async Function TranslateBatch(texts As List(Of String), targetLang As String) As Task(Of List(Of String))
        Return Await TranslationCacheService.Instance.TranslateBatchAsync(texts, targetLang)
    End Function

    ''' <summary>
    ''' Traduce una lista di testi in batch restituendo il risultato strutturato dettagliato (TODO #69).
    ''' </summary>
    Public Shared Async Function TranslateBatchDetailed(texts As List(Of String), targetLang As String, Optional cancellationToken As CancellationToken = Nothing) As Task(Of TranslationBatchResult)
        Return Await TranslationCacheService.Instance.TranslateBatchDetailedAsync(texts, targetLang, cancellationToken)
    End Function
End Class

''' <summary>
''' Represents a supported UI language (display name and ISO code).
''' </summary>
Public Class LanguageInfo
    Public Property Name As String
    Public Property Code As String

    Public Overrides Function ToString() As String
        Return If(Name, String.Empty)
    End Function
End Class
