Option Explicit On
Option Strict On

Imports System
Imports System.Collections.Generic
Imports System.Globalization
Imports System.Linq
Imports System.Text
Imports System.Text.Json

''' <summary>
''' Rappresenta il risultato parsato di uno step di verifica o esecuzione dello script di invio massivo.
''' </summary>
Public Class BulkStepResult
    Public Property Status As String = String.Empty
    Public Property ErrorMessage As String = String.Empty
    Public Property Detail As String = String.Empty
    Public Property CurrentDraft As String = String.Empty
End Class

''' <summary>
''' Evaluation metrics for a single CSV delimiter candidate.
''' </summary>
Public Class CsvDelimiterCandidate
    Public Property Delimiter As Char
    Public Property UnquotedCount As Integer
    Public Property ConsistentRecordCount As Integer
    Public Property TotalRecordCount As Integer
    Public Property HeaderColumnCount As Integer
    Public Property DominantColumnCount As Integer
    Public Property MatchedHeaderCount As Integer
    Public Property SampleFirstRow As New List(Of String)()
    Public Property Score As Integer
End Class

''' <summary>
''' Result of CSV delimiter autodetection and ambiguity analysis.
''' </summary>
Public Class CsvDelimiterAnalysis
    Public Property DetectedDelimiter As Char = ","c
    Public Property IsAmbiguous As Boolean = False
    Public Property Candidates As New List(Of CsvDelimiterCandidate)()
End Class

''' <summary>
''' Pure-CLR contact record extracted from tabular CSV or Excel rows.
''' </summary>
Public Class CsvParsedContact
    Public Property Phone As String = String.Empty
    Public Property Username As String = String.Empty
    Public Property FirstName As String = String.Empty
    Public Property LastName As String = String.Empty
    Public Property Company As String = String.Empty
    Public Property CustomText As String = String.Empty
End Class

''' <summary>
''' Policy e logiche deterministiche per la prevenzione di falsi positivi nell'invio massivo (TODO #79).
''' Isola il controllo delle bozze preesistenti, la validazione dell'identità del destinatario,
''' la generazione degli script di interazione e la verifica della conferma osservabile del client.
''' </summary>
Public Module BulkSenderPolicy

    ''' <summary>
    ''' Normalizza il testo per il confronto (rimuove spazi superflui, normalizza a capo e converte spazi indivisibili).
    ''' </summary>
    Public Function NormalizeText(text As String) As String
        If String.IsNullOrEmpty(text) Then Return String.Empty
        Return text.Replace(ChrW(&HA0), " "c).Replace(vbCrLf, vbLf).Replace(vbCr, vbLf).Trim()
    End Function

    ''' <summary>
    ''' Verifica se il testo attualmente presente nella casella di digitazione costituisce una bozza in conflitto
    ''' con il messaggio atteso (previene l'invio o sovrascrittura di testi preesistenti dell'utente).
    ''' </summary>
    Public Function IsDraftConflict(existingText As String, expectedText As String) As Boolean
        Dim normExisting = NormalizeText(existingText)
        Dim normExpected = NormalizeText(expectedText)

        If String.IsNullOrEmpty(normExisting) Then
            Return False
        End If

        Return Not String.Equals(normExisting, normExpected, StringComparison.Ordinal)
    End Function

    ''' <summary>
    ''' Verifica se l'intestazione o il contesto della chat aperta corrisponde al destinatario desiderato
    ''' (previene l'invio involontario alla chat precedente prima del caricamento della nuova navigazione).
    ''' </summary>
    Public Function MatchesRecipient(headerText As String, expectedPhone As String, expectedUser As String, expectedName As String) As Boolean
        If String.IsNullOrWhiteSpace(headerText) Then Return False
        Dim normHeader = headerText.ToLowerInvariant()

        ' 1. Corrispondenza cifre numero telefonico (almeno le ultime 6 cifre)
        If Not String.IsNullOrWhiteSpace(expectedPhone) Then
            Dim digits = New String(expectedPhone.Where(AddressOf Char.IsDigit).ToArray())
            If digits.Length >= 6 Then
                Dim last6 = If(digits.Length > 6, digits.Substring(digits.Length - 6), digits)
                Dim headerDigits = New String(headerText.Where(AddressOf Char.IsDigit).ToArray())
                If headerDigits.Contains(last6) Then Return True
            End If
        End If

        ' 2. Corrispondenza username Telegram
        If Not String.IsNullOrWhiteSpace(expectedUser) Then
            Dim cleanUser = expectedUser.Trim().TrimStart("@"c).ToLowerInvariant()
            If cleanUser.Length >= 3 AndAlso normHeader.Contains(cleanUser) Then Return True
        End If

        ' 3. Corrispondenza parti anagrafiche del nome (almeno 3 caratteri)
        If Not String.IsNullOrWhiteSpace(expectedName) AndAlso expectedName.Trim() <> "-" Then
            Dim parts = expectedName.Split({" "c, ","c, "-"c}, StringSplitOptions.RemoveEmptyEntries)
            For Each p In parts
                Dim term = p.Trim().ToLowerInvariant()
                If term.Length >= 3 AndAlso normHeader.Contains(term) Then Return True
            Next
        End If

        Return False
    End Function

    ''' <summary>
    ''' Determina se l'invio è confermato osservando lo stato della casella di input e degli indicatori del client.
    ''' </summary>
    Public Function IsSendConfirmed(inputCurrentText As String, actionTriggered As Boolean, isSendButtonVisible As Boolean) As Boolean
        If Not actionTriggered Then Return False
        Dim normInput = NormalizeText(inputCurrentText)

        ' La conferma osservabile primaria è che il campo di digitazione sia stato completamente svuotato dal client
        If String.IsNullOrEmpty(normInput) Then
            ' E che il pulsante di invio non sia più visibile (trasformato in icona microfono)
            If Not isSendButtonVisible Then
                Return True
            End If
            ' Se anche l'input è vuoto ma il pulsante invio non è stato ancora aggiornato, l'azzeramento dell'input conferma l'accettazione
            Return True
        End If

        Return False
    End Function

    ''' <summary>
    ''' Costruisce lo script JavaScript di verifica e automazione per WhatsApp Web.
    ''' </summary>
    Public Function BuildWhatsAppScript(message As String, expectedPhoneDigits As String, actionTriggered As Boolean) As String
        Dim jsonMsg = JsonSerializer.Serialize(message)
        Dim jsonPhone = JsonSerializer.Serialize(If(expectedPhoneDigits, String.Empty))
        Dim actionTriggeredJs = If(actionTriggered, "true", "false")

        Return "(function() {" &
               "  try {" &
               "    var popups = document.querySelectorAll('div[data-animate-modal-popup=""true""], [role=""dialog""]');" &
               "    for (var i = 0; i < popups.length; i++) {" &
               "      var text = popups[i].innerText || '';" &
               "      var lowText = text.toLowerCase();" &
               "      if (lowText.indexOf('invalid') !== -1 || lowText.indexOf('valido') !== -1 || lowText.indexOf('url') !== -1) {" &
               "        var okBtn = popups[i].querySelector('button');" &
               "        if (okBtn) okBtn.click();" &
               "        return JSON.stringify({ status: 'INVALID_NUMBER', msg: text });" &
               "      }" &
               "    }" &
               "    var input = document.querySelector('footer div[contenteditable=""true""], div[data-testid=""conversation-compose-box-input""]');" &
               "    var sendBtn = document.querySelector('button[aria-label=""Send""], button[aria-label=""Invia""], span[data-icon=""send""], span[data-icon=""wds-ic-send-filled""]');" &
               "    var isSendBtnVisible = !!(sendBtn && (sendBtn.offsetWidth > 0 || sendBtn.offsetHeight > 0 || (sendBtn.closest('button') && sendBtn.closest('button').offsetWidth > 0)));" &
               "    var currentInputText = input ? (input.innerText || '').replace(/\u00a0/g, ' ').trim() : '';" &
               "    var desiredText = " & jsonMsg & ".replace(/\u00a0/g, ' ').trim();" &
               "    var actionTriggered = " & actionTriggeredJs & ";" &
               "    if (actionTriggered) {" &
               "      if (currentInputText.length === 0 && !isSendBtnVisible) {" &
               "        return JSON.stringify({ status: 'CONFIRMED_SENT' });" &
               "      }" &
               "      if (currentInputText.length === 0) {" &
               "        return JSON.stringify({ status: 'CONFIRMED_SENT' });" &
               "      }" &
               "      return JSON.stringify({ status: 'WAITING_CONFIRMATION', currentText: currentInputText });" &
               "    }" &
               "    if (!input) {" &
               "      return JSON.stringify({ status: 'WAITING', detail: 'composer_not_found' });" &
               "    }" &
               "    if (currentInputText.length > 0) {" &
               "      if (currentInputText === desiredText || currentInputText.indexOf(desiredText) !== -1 || desiredText.indexOf(currentInputText) !== -1) {" &
               "        var btn = sendBtn ? (sendBtn.tagName === 'BUTTON' ? sendBtn : sendBtn.closest('button')) : null;" &
               "        if (btn && !btn.disabled) {" &
               "          btn.click();" &
               "        } else {" &
               "          input.focus();" &
               "          var evDown = new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', which: 13, keyCode: 13, bubbles: true });" &
               "          var evPress = new KeyboardEvent('keypress', { key: 'Enter', code: 'Enter', which: 13, keyCode: 13, bubbles: true });" &
               "          var evUp = new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', which: 13, keyCode: 13, bubbles: true });" &
               "          input.dispatchEvent(evDown);" &
               "          input.dispatchEvent(evPress);" &
               "          input.dispatchEvent(evUp);" &
               "        }" &
               "        return JSON.stringify({ status: 'TRIGGERED' });" &
               "      } else {" &
               "        return JSON.stringify({ status: 'DRAFT_CONFLICT', currentDraft: currentInputText });" &
               "      }" &
               "    } else {" &
               "      return JSON.stringify({ status: 'WAITING', detail: 'input_loading_from_url' });" &
               "    }" &
               "  } catch(e) {" &
               "    return JSON.stringify({ status: 'ERROR', error: e.message });" &
               "  }" &
               "})();"
    End Function

    ''' <summary>
    ''' Costruisce lo script JavaScript di verifica e automazione per Telegram Web (K e A).
    ''' </summary>
    Public Function BuildTelegramScript(message As String, expectedUserOrPhone As String, actionTriggered As Boolean) As String
        Dim jsonMsg = JsonSerializer.Serialize(message)
        Dim jsonTarget = JsonSerializer.Serialize(If(expectedUserOrPhone, String.Empty))
        Dim actionTriggeredJs = If(actionTriggered, "true", "false")

        Return "(function() {" &
               "  try {" &
               "    var popups = document.querySelectorAll('.popup-body, .modal-dialog, .toast, .error-message, .c-ripple');" &
               "    for (var i = 0; i < popups.length; i++) {" &
               "      var text = popups[i].innerText || '';" &
               "      var low = text.toLowerCase();" &
               "      if (low.indexOf('not found') !== -1 || low.indexOf('non trovato') !== -1 || low.indexOf(""doesn't exist"") !== -1) {" &
               "        return JSON.stringify({ status: 'USER_NOT_FOUND', msg: text });" &
               "      }" &
               "    }" &
               "    var input = document.querySelector('.input-message-input, div.composer-content, div.input-message-container div[contenteditable=""true""], .input-message-document div[contenteditable=""true""]');" &
               "    var sendBtn = document.querySelector('button.btn-send, button.send, div.btn-send, button.main-button.send');" &
               "    var isSendBtnVisible = !!(sendBtn && !sendBtn.disabled && (sendBtn.offsetWidth > 0 || sendBtn.offsetHeight > 0));" &
               "    var currentInputText = input ? (input.innerText || input.textContent || '').replace(/\u00a0/g, ' ').trim() : '';" &
               "    var desiredText = " & jsonMsg & ".replace(/\u00a0/g, ' ').trim();" &
               "    var actionTriggered = " & actionTriggeredJs & ";" &
               "    if (actionTriggered) {" &
               "      if (currentInputText.length === 0) {" &
               "        return JSON.stringify({ status: 'CONFIRMED_SENT' });" &
               "      }" &
               "      return JSON.stringify({ status: 'WAITING_CONFIRMATION', currentText: currentInputText });" &
               "    }" &
               "    if (!input) {" &
               "      return JSON.stringify({ status: 'WAITING', detail: 'composer_not_found' });" &
               "    }" &
               "    if (currentInputText.length > 0) {" &
               "      if (currentInputText !== desiredText) {" &
               "        return JSON.stringify({ status: 'DRAFT_CONFLICT', currentDraft: currentInputText });" &
               "      }" &
               "    } else {" &
               "      input.focus();" &
               "      document.execCommand('insertText', false, " & jsonMsg & ");" &
               "      input.dispatchEvent(new Event('input', { bubbles: true }));" &
               "      input.dispatchEvent(new Event('change', { bubbles: true }));" &
               "      currentInputText = (input.innerText || input.textContent || '').replace(/\u00a0/g, ' ').trim();" &
               "      if (currentInputText.length === 0) {" &
               "        input.innerText = " & jsonMsg & ";" &
               "        input.dispatchEvent(new Event('input', { bubbles: true }));" &
               "        input.dispatchEvent(new Event('change', { bubbles: true }));" &
               "      }" &
               "    }" &
               "    var btn = sendBtn ? (sendBtn.tagName === 'BUTTON' ? sendBtn : sendBtn.closest('button')) : null;" &
               "    if (btn && !btn.disabled) {" &
               "      btn.click();" &
               "    } else {" &
               "      input.focus();" &
               "      var evDown = new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', which: 13, keyCode: 13, bubbles: true });" &
               "      var evPress = new KeyboardEvent('keypress', { key: 'Enter', code: 'Enter', which: 13, keyCode: 13, bubbles: true });" &
               "      var evUp = new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', which: 13, keyCode: 13, bubbles: true });" &
               "      input.dispatchEvent(evDown);" &
               "      input.dispatchEvent(evPress);" &
               "      input.dispatchEvent(evUp);" &
               "    }" &
               "    return JSON.stringify({ status: 'TRIGGERED' });" &
               "  } catch(e) {" &
               "    return JSON.stringify({ status: 'ERROR', error: e.message });" &
               "  }" &
               "})();"
    End Function

    ''' <summary>
    ''' Analizza in modo sicuro il risultato JSON restituito dallo script WebView2.
    ''' </summary>
    Public Function ParseScriptResult(rawJson As String) As BulkStepResult
        Dim res As New BulkStepResult With {.Status = "WAITING"}
        If String.IsNullOrWhiteSpace(rawJson) OrElse rawJson = "null" Then
            Return res
        End If

        Try
            Dim unescaped As String = rawJson
            If rawJson.StartsWith(""""c) AndAlso rawJson.EndsWith(""""c) Then
                unescaped = JsonSerializer.Deserialize(Of String)(rawJson)
            End If

            If String.IsNullOrWhiteSpace(unescaped) Then
                Return res
            End If

            Using doc = JsonDocument.Parse(unescaped)
                Dim root = doc.RootElement
                Dim statusProp As JsonElement = Nothing
                If root.TryGetProperty("status", statusProp) Then
                    res.Status = statusProp.GetString()
                End If
                Dim msgProp As JsonElement = Nothing
                If root.TryGetProperty("msg", msgProp) Then
                    res.ErrorMessage = msgProp.GetString()
                ElseIf root.TryGetProperty("error", msgProp) Then
                    res.ErrorMessage = msgProp.GetString()
                End If
                Dim detailProp As JsonElement = Nothing
                If root.TryGetProperty("detail", detailProp) Then
                    res.Detail = detailProp.GetString()
                End If
                Dim draftProp As JsonElement = Nothing
                If root.TryGetProperty("currentDraft", draftProp) Then
                    res.CurrentDraft = draftProp.GetString()
                End If
            End Using
        Catch ex As Exception
            res.Status = "ERROR"
            res.ErrorMessage = ex.Message
        End Try

        Return res
    End Function

    Private Function StripUtf8Bom(text As String) As String
        If Not String.IsNullOrEmpty(text) AndAlso text(0) = ChrW(&HFEFF) Then
            Return text.Substring(1)
        End If
        Return text
    End Function

    ''' <summary>
    ''' Analyzes candidate CSV delimiters (comma, semicolon, tab) strictly outside quoted fields (RFC 4180)
    ''' and determines whether the delimiter is unambiguous or requires explicit user selection (TASK-0084).
    ''' </summary>
    Public Function AnalyzeCsvDelimiter(csvContent As String) As CsvDelimiterAnalysis
        Dim result As New CsvDelimiterAnalysis()
        Dim text = StripUtf8Bom(csvContent)
        If String.IsNullOrWhiteSpace(text) Then Return result

        Dim commaCount = 0
        Dim semiCount = 0
        Dim tabCount = 0
        Dim inQuotes = False
        Dim fieldWasQuoted = False
        Dim fieldHasNonWhitespace = False
        Dim maxCharsToSample = Math.Min(text.Length, 32768)

        Dim i = 0
        While i < maxCharsToSample
            Dim c = text(i)
            If inQuotes Then
                If c = """"c Then
                    If i + 1 < maxCharsToSample AndAlso text(i + 1) = """"c Then
                        i += 1
                    Else
                        inQuotes = False
                    End If
                End If
            Else
                If c = """"c AndAlso Not fieldWasQuoted AndAlso Not fieldHasNonWhitespace Then
                    inQuotes = True
                    fieldWasQuoted = True
                ElseIf c = ","c OrElse c = ";"c OrElse c = ControlChars.Tab Then
                    If c = ","c Then
                        commaCount += 1
                    ElseIf c = ";"c Then
                        semiCount += 1
                    Else
                        tabCount += 1
                    End If
                    fieldWasQuoted = False
                    fieldHasNonWhitespace = False
                ElseIf c = ControlChars.Cr OrElse c = ControlChars.Lf Then
                    fieldWasQuoted = False
                    fieldHasNonWhitespace = False
                ElseIf Not Char.IsWhiteSpace(c) Then
                    fieldHasNonWhitespace = True
                End If
            End If
            i += 1
        End While

        Dim countsByDelim As New Dictionary(Of Char, Integer) From {
            {","c, commaCount},
            {";"c, semiCount},
            {ControlChars.Tab, tabCount}
        }

        Dim activeDelims = countsByDelim.Where(Function(kv) kv.Value > 0).Select(Function(kv) kv.Key).ToList()
        If activeDelims.Count = 0 Then
            result.DetectedDelimiter = ","c
            result.IsAmbiguous = False
            Return result
        End If

        For Each d In activeDelims
            Dim sampleRows = ParseCsvRecords(text, d, 25)
            Dim candidate = BuildDelimiterCandidate(d, countsByDelim(d), sampleRows)
            result.Candidates.Add(candidate)
        Next

        result.Candidates.Sort(Function(a, b) b.Score.CompareTo(a.Score))
        result.DetectedDelimiter = result.Candidates(0).Delimiter

        If result.Candidates.Count >= 2 Then
            Dim top = result.Candidates(0)
            Dim second = result.Candidates(1)
            Dim topIsClean = IsCleanMultiColumnCandidate(top)
            Dim secondIsClean = IsCleanMultiColumnCandidate(second)

            If topIsClean AndAlso Not secondIsClean Then
                result.IsAmbiguous = False
            ElseIf topIsClean AndAlso secondIsClean Then
                Dim clearHeaderWin = (top.MatchedHeaderCount >= 2 AndAlso top.MatchedHeaderCount > second.MatchedHeaderCount AndAlso top.DominantColumnCount > second.DominantColumnCount)
                result.IsAmbiguous = Not clearHeaderWin
            Else
                result.IsAmbiguous = True
            End If
        End If

        Return result
    End Function

    Private Function IsCleanMultiColumnCandidate(candidate As CsvDelimiterCandidate) As Boolean
        Return candidate.TotalRecordCount >= 2 AndAlso
               candidate.DominantColumnCount >= 2 AndAlso
               candidate.ConsistentRecordCount = candidate.TotalRecordCount
    End Function

    Private Function BuildDelimiterCandidate(delimiter As Char, unquotedCount As Integer, sampleRows As List(Of List(Of String))) As CsvDelimiterCandidate
        Dim candidate As New CsvDelimiterCandidate With {
            .Delimiter = delimiter,
            .UnquotedCount = unquotedCount,
            .TotalRecordCount = sampleRows.Count
        }

        If sampleRows.Count > 0 Then
            candidate.SampleFirstRow = sampleRows(0)
            candidate.HeaderColumnCount = sampleRows(0).Count
            candidate.MatchedHeaderCount = CountMatchedContactHeaders(sampleRows(0))

            Dim counts = sampleRows.GroupBy(Function(r) r.Count).
                Select(Function(g) New With {.Columns = g.Key, .Rows = g.Count()}).
                OrderByDescending(Function(x) x.Rows).
                ThenByDescending(Function(x) If(x.Columns >= 2, 1, 0)).
                ThenByDescending(Function(x) x.Columns).
                First()

            candidate.DominantColumnCount = counts.Columns
            candidate.ConsistentRecordCount = counts.Rows
        End If

        Dim score = 0
        If IsCleanMultiColumnCandidate(candidate) Then
            score += 100000
        End If
        If candidate.DominantColumnCount >= 2 AndAlso candidate.TotalRecordCount > 0 Then
            score += CInt(Math.Round((CDbl(candidate.ConsistentRecordCount) / CDbl(candidate.TotalRecordCount)) * 10000.0))
        End If
        If candidate.HeaderColumnCount >= 2 AndAlso candidate.HeaderColumnCount = candidate.DominantColumnCount Then
            score += 2000
        End If
        score += candidate.MatchedHeaderCount * 1000
        score += Math.Min(unquotedCount, 999)
        candidate.Score = score
        Return candidate
    End Function

    ''' <summary>
    ''' Detects the CSV delimiter (, ; \t) strictly outside quoted fields (RFC 4180) (TASK-0084).
    ''' </summary>
    Public Function DetectCsvDelimiter(csvContent As String) As Char
        Return AnalyzeCsvDelimiter(csvContent).DetectedDelimiter
    End Function

    ''' <summary>
    ''' Parses CSV content into complete RFC 4180 records, preserving multiline quoted fields,
    ''' unescaping doubled double-quotes (""), and ignoring delimiters/newlines inside quotes (TASK-0084).
    ''' </summary>
    Public Function ParseCsvRecords(csvContent As String, delimiter As Char) As List(Of List(Of String))
        Return ParseCsvRecords(csvContent, delimiter, Integer.MaxValue)
    End Function

    ''' <summary>
    ''' Parses up to <paramref name="maxRecords"/> RFC 4180 CSV records from <paramref name="csvContent"/>.
    ''' </summary>
    Public Function ParseCsvRecords(csvContent As String, delimiter As Char, maxRecords As Integer) As List(Of List(Of String))
        Dim records As New List(Of List(Of String))()
        Dim text = StripUtf8Bom(csvContent)
        If String.IsNullOrWhiteSpace(text) OrElse maxRecords <= 0 Then Return records

        Dim currentRecord As New List(Of String)()
        Dim currentField As New StringBuilder()
        Dim inQuotes = False
        Dim fieldWasQuoted = False
        Dim i = 0
        Dim len = text.Length

        While i < len
            Dim c = text(i)

            If inQuotes Then
                If c = """"c Then
                    If i + 1 < len AndAlso text(i + 1) = """"c Then
                        currentField.Append(""""c)
                        i += 1
                    Else
                        inQuotes = False
                    End If
                Else
                    currentField.Append(c)
                End If
            Else
                If c = """"c AndAlso Not fieldWasQuoted AndAlso String.IsNullOrWhiteSpace(currentField.ToString()) Then
                    ' Discard leading whitespace before an opening quote while preserving quoted content verbatim.
                    currentField.Clear()
                    inQuotes = True
                    fieldWasQuoted = True
                ElseIf c = delimiter Then
                    currentRecord.Add(FinalizeCsvField(currentField, fieldWasQuoted))
                    currentField.Clear()
                    fieldWasQuoted = False
                ElseIf c = ControlChars.Cr OrElse c = ControlChars.Lf Then
                    If c = ControlChars.Cr AndAlso i + 1 < len AndAlso text(i + 1) = ControlChars.Lf Then
                        i += 1
                    End If
                    currentRecord.Add(FinalizeCsvField(currentField, fieldWasQuoted))
                    currentField.Clear()
                    fieldWasQuoted = False

                    If currentRecord.Count > 1 OrElse (currentRecord.Count = 1 AndAlso Not String.IsNullOrWhiteSpace(currentRecord(0))) Then
                        records.Add(currentRecord)
                        If records.Count >= maxRecords Then Return records
                    End If
                    currentRecord = New List(Of String)()
                ElseIf fieldWasQuoted AndAlso Char.IsWhiteSpace(c) Then
                    ' Ignore unquoted trailing whitespace after a closing quote.
                Else
                    currentField.Append(c)
                End If
            End If

            i += 1
        End While

        If currentField.Length > 0 OrElse fieldWasQuoted OrElse currentRecord.Count > 0 Then
            currentRecord.Add(FinalizeCsvField(currentField, fieldWasQuoted))
            If currentRecord.Count > 1 OrElse (currentRecord.Count = 1 AndAlso Not String.IsNullOrWhiteSpace(currentRecord(0))) Then
                records.Add(currentRecord)
            End If
        End If

        Return records
    End Function

    Private Function FinalizeCsvField(fieldBuilder As StringBuilder, fieldWasQuoted As Boolean) As String
        Dim raw = fieldBuilder.ToString()
        Return If(fieldWasQuoted, raw, raw.Trim())
    End Function

    ''' <summary>
    ''' Parses CSV text and extracts normalized contact records, respecting explicit delimiter overrides.
    ''' </summary>
    Public Function ExtractContactsFromCsv(csvContent As String, Optional explicitDelimiter As Char? = Nothing) As List(Of CsvParsedContact)
        Dim text = StripUtf8Bom(csvContent)
        If String.IsNullOrWhiteSpace(text) Then Return New List(Of CsvParsedContact)()

        Dim delimiter As Char = If(explicitDelimiter.HasValue, explicitDelimiter.Value, DetectCsvDelimiter(text))
        Dim parsedRows = ParseCsvRecords(text, delimiter)
        Return ExtractContactsFromRows(parsedRows)
    End Function

    ''' <summary>
    ''' Maps parsed tabular rows (from CSV or Excel) into contact records with header auto-detection.
    ''' </summary>
    Public Function ExtractContactsFromRows(rows As IList(Of List(Of String))) As List(Of CsvParsedContact)
        Dim items As New List(Of CsvParsedContact)()
        If rows Is Nothing OrElse rows.Count = 0 Then Return items

        Dim phoneCol As Integer = -1
        Dim usernameCol As Integer = -1
        Dim firstNameCol As Integer = -1
        Dim lastNameCol As Integer = -1
        Dim companyCol As Integer = -1
        Dim customTextCol As Integer = -1
        Dim startRowIndex As Integer = 0

        Dim firstRow = rows(0)
        Dim colCount = firstRow.Count

        For c As Integer = 0 To colCount - 1
            Dim val = If(firstRow(c), String.Empty).Trim().ToLowerInvariant()
            If String.IsNullOrEmpty(val) Then Continue For

            If phoneCol = -1 AndAlso IsPhoneHeader(val) Then
                phoneCol = c
            ElseIf usernameCol = -1 AndAlso IsUsernameHeader(val) Then
                usernameCol = c
            ElseIf firstNameCol = -1 AndAlso IsFirstNameHeader(val) Then
                firstNameCol = c
            ElseIf lastNameCol = -1 AndAlso IsLastNameHeader(val) Then
                lastNameCol = c
            ElseIf companyCol = -1 AndAlso IsCompanyHeader(val) Then
                companyCol = c
            ElseIf customTextCol = -1 AndAlso IsTextHeader(val) Then
                customTextCol = c
            End If
        Next

        Dim hasExplicitHeaders = (phoneCol <> -1 OrElse usernameCol <> -1 OrElse firstNameCol <> -1 OrElse lastNameCol <> -1 OrElse companyCol <> -1 OrElse customTextCol <> -1)
        If hasExplicitHeaders Then
            startRowIndex = 1
        Else
            ' Apply positional column mapping only when no explicit header row was recognized.
            If colCount > 0 Then phoneCol = 0
            If colCount > 1 Then firstNameCol = 1
            If colCount > 2 Then lastNameCol = 2
            If colCount > 3 Then companyCol = 3
            If colCount > 4 Then customTextCol = 4
        End If

        For r As Integer = startRowIndex To rows.Count - 1
            Dim row = rows(r)
            Dim rawPhone = If(phoneCol >= 0 AndAlso phoneCol < row.Count, If(row(phoneCol), String.Empty), String.Empty)
            Dim rawUser = If(usernameCol >= 0 AndAlso usernameCol < row.Count, If(row(usernameCol), String.Empty), String.Empty)
            Dim rawFirst = If(firstNameCol >= 0 AndAlso firstNameCol < row.Count, If(row(firstNameCol), String.Empty), String.Empty)
            Dim rawLast = If(lastNameCol >= 0 AndAlso lastNameCol < row.Count, If(row(lastNameCol), String.Empty), String.Empty)
            Dim rawComp = If(companyCol >= 0 AndAlso companyCol < row.Count, If(row(companyCol), String.Empty), String.Empty)
            Dim rawText = If(customTextCol >= 0 AndAlso customTextCol < row.Count, If(row(customTextCol), String.Empty), String.Empty)

            If String.IsNullOrWhiteSpace(rawUser) AndAlso rawPhone.Trim().StartsWith("@") Then
                rawUser = rawPhone.Trim()
                rawPhone = String.Empty
            End If

            Dim cleanPhone = CleanPhoneNumber(rawPhone)
            Dim cleanUser = rawUser.Trim()

            If Not String.IsNullOrWhiteSpace(cleanPhone) OrElse Not String.IsNullOrWhiteSpace(cleanUser) OrElse Not String.IsNullOrWhiteSpace(rawFirst) Then
                items.Add(New CsvParsedContact With {
                    .Phone = cleanPhone,
                    .Username = cleanUser,
                    .FirstName = rawFirst,
                    .LastName = rawLast,
                    .Company = rawComp,
                    .CustomText = rawText
                })
            End If
        Next

        Return items
    End Function

    Public Function CleanPhoneNumber(raw As String) As String
        If String.IsNullOrWhiteSpace(raw) Then Return String.Empty
        Dim trimmed = raw.Trim().Replace(" ", "").Replace("-", "").Replace(".", "").Replace("(", "").Replace(")", "").Replace("/", "")
        If trimmed.Contains("E+", StringComparison.OrdinalIgnoreCase) Then
            Dim dbl As Double
            If Double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, dbl) Then
                Return CLng(dbl).ToString(CultureInfo.InvariantCulture)
            End If
        End If
        Return trimmed
    End Function

    Private Function CountMatchedContactHeaders(headerRow As IList(Of String)) As Integer
        If headerRow Is Nothing Then Return 0
        Dim matchedRoles = 0
        Dim hasPhone = False
        Dim hasUser = False
        Dim hasFirst = False
        Dim hasLast = False
        Dim hasComp = False
        Dim hasText = False

        For Each cell In headerRow
            Dim val = If(cell, String.Empty).Trim().ToLowerInvariant()
            If String.IsNullOrEmpty(val) Then Continue For

            If Not hasPhone AndAlso IsPhoneHeader(val) Then
                hasPhone = True
                matchedRoles += 1
            ElseIf Not hasUser AndAlso IsUsernameHeader(val) Then
                hasUser = True
                matchedRoles += 1
            ElseIf Not hasFirst AndAlso IsFirstNameHeader(val) Then
                hasFirst = True
                matchedRoles += 1
            ElseIf Not hasLast AndAlso IsLastNameHeader(val) Then
                hasLast = True
                matchedRoles += 1
            ElseIf Not hasComp AndAlso IsCompanyHeader(val) Then
                hasComp = True
                matchedRoles += 1
            ElseIf Not hasText AndAlso IsTextHeader(val) Then
                hasText = True
                matchedRoles += 1
            End If
        Next
        Return matchedRoles
    End Function

    Public Function IsPhoneHeader(h As String) As Boolean
        Return h.Contains("telef") OrElse h.Contains("phone") OrElse h.Contains("cell") OrElse
               h.Contains("mobil") OrElse h.Contains("num") OrElse h.Contains("contatt") OrElse h = "tel"
    End Function

    Public Function IsUsernameHeader(h As String) As Boolean
        Return h.Contains("username") OrElse h.Contains("utente") OrElse h.Contains("user") OrElse
               h.Contains("nick") OrElse h.Contains("handle") OrElse h.Contains("telegram") OrElse
               h.Contains("tg") OrElse h.StartsWith("@")
    End Function

    Public Function IsFirstNameHeader(h As String) As Boolean
        Return (h.Contains("nome") AndAlso Not h.Contains("cognome")) OrElse
               h = "name" OrElse h = "firstname" OrElse h = "first name" OrElse h = "first_name"
    End Function

    Public Function IsLastNameHeader(h As String) As Boolean
        Return h.Contains("cognome") OrElse h.Contains("surname") OrElse
               h = "lastname" OrElse h = "last name" OrElse h = "last_name"
    End Function

    Public Function IsCompanyHeader(h As String) As Boolean
        Return h.Contains("aziend") OrElse h.Contains("company") OrElse h.Contains("societ") OrElse
               h.Contains("ditta") OrElse h.Contains("ragione") OrElse h.Contains("ragione_sociale") OrElse h.Contains("business")
    End Function

    Public Function IsTextHeader(h As String) As Boolean
        Return h.Contains("testo") OrElse h.Contains("messagg") OrElse h.Contains("text") OrElse
               h.Contains("message") OrElse h.Contains("msg") OrElse h.Contains("body") OrElse h.Contains("note")
    End Function

    ''' <summary>
    ''' Verifica se la piattaforma specificata supporta lo strumento di invio massivo.
    ''' </summary>
    Public Function IsPlatformSupported(platformDef As PlatformDefinition) As Boolean
        If platformDef Is Nothing Then Return False
        Return platformDef.SupportsBulkSender
    End Function

End Module

''' <summary>
''' Esito finale dell'invio massivo (TODO #80).
''' </summary>
Public Enum BulkSenderOutcome
    Running
    Stopping
    Completed
    Cancelled
    Failed
End Enum

''' <summary>
''' Coordinatore thread-safe della concorrenza e degli stati di esecuzione dell'invio massivo (TODO #80).
''' </summary>
Public Class BulkSenderExecutionCoordinator
    Private ReadOnly _syncLock As New Object()

    Public Property IsRunning As Boolean = False
    Public Property IsStopping As Boolean = False

    Public Function TryBeginExecution() As Boolean
        SyncLock _syncLock
            If IsRunning OrElse IsStopping Then Return False
            IsRunning = True
            IsStopping = False
            Return True
        End SyncLock
    End Function

    Public Sub BeginStop()
        SyncLock _syncLock
            If IsRunning Then
                IsStopping = True
            End If
        End SyncLock
    End Sub

    Public Sub EndExecution()
        SyncLock _syncLock
            IsRunning = False
            IsStopping = False
        End SyncLock
    End Sub

    Public Function DetermineOutcome(sentCount As Integer, errorCount As Integer, total As Integer, wasCancelled As Boolean, errorOccurred As Boolean) As BulkSenderOutcome
        If wasCancelled Then Return BulkSenderOutcome.Cancelled
        If errorOccurred Then Return BulkSenderOutcome.Failed
        Return BulkSenderOutcome.Completed
    End Function
End Class
