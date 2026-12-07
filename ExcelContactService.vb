Imports System.IO
Imports System.Text
Imports System.Data
Imports System.Linq
Imports ExcelDataReader

''' <summary>
''' Service for loading, parsing, and normalizing contact lists from Excel (.xlsx, .xls) and CSV files.
''' Supports phone numbers, Telegram @usernames, first/last name, company, and custom message text.
''' </summary>
Public Class ExcelContactService
    Shared Sub New()
        Try
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)
        Catch
        End Try
    End Sub

    ''' <summary>
    ''' Loads contacts from the specified Excel (.xlsx, .xls) or CSV (.csv, .txt) file.
    ''' </summary>
    Public Shared Function LoadContactsFromFile(filePath As String, Optional explicitDelimiter As Char? = Nothing) As List(Of BulkContactItem)
        If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
            Throw New FileNotFoundException("File not found.", filePath)
        End If

        Dim ext = Path.GetExtension(filePath).ToLowerInvariant()
        If ext = ".csv" OrElse ext = ".txt" Then
            Return LoadContactsFromCsv(filePath, explicitDelimiter)
        ElseIf ext = ".xlsx" OrElse ext = ".xls" Then
            Return LoadContactsFromExcel(filePath)
        Else
            Throw New NotSupportedException($"Unsupported file format '{ext}'. Please use .xlsx, .xls, or .csv files.")
        End If
    End Function

    ''' <summary>
    ''' Analyzes a CSV file's delimiters outside quoted fields to detect ambiguity before parsing (TASK-0084).
    ''' </summary>
    Public Shared Function AnalyzeCsvDelimiter(filePath As String) As CsvDelimiterAnalysis
        If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
            Return New CsvDelimiterAnalysis()
        End If

        Dim csvContent = ReadCsvContent(filePath)
        Return BulkSenderPolicy.AnalyzeCsvDelimiter(csvContent)
    End Function

    ''' <summary>
    ''' Reads a CSV file using BOM detection, strict UTF-8 validation, and Windows-1252 fallback.
    ''' </summary>
    Public Shared Function ReadCsvContent(filePath As String) As String
        If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
            Return String.Empty
        End If

        Dim bytes = File.ReadAllBytes(filePath)
        If bytes.Length = 0 Then Return String.Empty

        If bytes.Length >= 3 AndAlso bytes(0) = &HEF AndAlso bytes(1) = &HBB AndAlso bytes(2) = &HBF Then
            Return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
        ElseIf bytes.Length >= 2 AndAlso bytes(0) = &HFF AndAlso bytes(1) = &HFE Then
            Return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2)
        ElseIf bytes.Length >= 2 AndAlso bytes(0) = &HFE AndAlso bytes(1) = &HFF Then
            Return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2)
        End If

        Try
            Dim strictUtf8 As New UTF8Encoding(encoderShouldEmitUTF8Identifier:=False, throwOnInvalidBytes:=True)
            Return strictUtf8.GetString(bytes)
        Catch ex As DecoderFallbackException
            Try
                Return Encoding.GetEncoding(1252).GetString(bytes)
            Catch
                Return Encoding.UTF8.GetString(bytes)
            End Try
        End Try
    End Function

    ''' <summary>
    ''' Reads an Excel spreadsheet (.xlsx or .xls) using ExcelDataReader.
    ''' </summary>
    Private Shared Function LoadContactsFromExcel(filePath As String) As List(Of BulkContactItem)
        Dim rows As New List(Of List(Of String))()

        Using stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            Using reader = ExcelReaderFactory.CreateReader(stream)
                Dim result = reader.AsDataSet(New ExcelDataSetConfiguration() With {
                    .ConfigureDataTable = Function(__) New ExcelDataTableConfiguration() With {
                        .UseHeaderRow = False
                    }
                })

                If result.Tables.Count = 0 Then Return New List(Of BulkContactItem)()

                Dim table = result.Tables(0)
                If table.Rows.Count = 0 Then Return New List(Of BulkContactItem)()

                Dim colCount = table.Columns.Count
                For r As Integer = 0 To table.Rows.Count - 1
                    Dim row = table.Rows(r)
                    Dim rowCells As New List(Of String)(colCount)
                    For c As Integer = 0 To colCount - 1
                        rowCells.Add(FormatCellValue(row(c)))
                    Next
                    rows.Add(rowCells)
                Next
            End Using
        End Using

        Return MapToBulkContactItems(BulkSenderPolicy.ExtractContactsFromRows(rows))
    End Function

    ''' <summary>
    ''' Reads a CSV file supporting multiple delimiters (, ; \t), RFC 4180 multiline quoted fields,
    ''' escaped quotes (""), and optional explicit delimiter override (TASK-0084).
    ''' </summary>
    Public Shared Function LoadContactsFromCsv(filePath As String, Optional explicitDelimiter As Char? = Nothing) As List(Of BulkContactItem)
        If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
            Return New List(Of BulkContactItem)()
        End If

        Dim csvContent = ReadCsvContent(filePath)
        If String.IsNullOrWhiteSpace(csvContent) Then
            Return New List(Of BulkContactItem)()
        End If

        Dim parsedContacts = BulkSenderPolicy.ExtractContactsFromCsv(csvContent, explicitDelimiter)
        Return MapToBulkContactItems(parsedContacts)
    End Function

    Private Shared Function MapToBulkContactItems(parsedContacts As IList(Of CsvParsedContact)) As List(Of BulkContactItem)
        Dim items As New List(Of BulkContactItem)(If(parsedContacts?.Count, 0))
        If parsedContacts Is Nothing Then Return items

        For Each c In parsedContacts
            items.Add(New BulkContactItem With {
                .Phone = c.Phone,
                .Username = c.Username,
                .FirstName = c.FirstName,
                .LastName = c.LastName,
                .Company = c.Company,
                .CustomText = c.CustomText,
                .Status = "In attesa"
            })
        Next

        Return items
    End Function

    ''' <summary>
    ''' Detects the CSV delimiter (, ; \t) strictly outside quoted fields (RFC 4180).
    ''' </summary>
    Public Shared Function DetectCsvDelimiter(csvContent As String) As Char
        Return BulkSenderPolicy.DetectCsvDelimiter(csvContent)
    End Function

    ''' <summary>
    ''' Overload for an array of text lines.
    ''' </summary>
    Public Shared Function DetectCsvDelimiter(lines As String()) As Char
        If lines Is Nothing OrElse lines.Length = 0 Then Return ","c
        Return BulkSenderPolicy.DetectCsvDelimiter(String.Join(vbLf, lines))
    End Function

    ''' <summary>
    ''' Parses CSV content into RFC 4180 records preserving multiline quoted fields and escaped quotes.
    ''' </summary>
    Public Shared Function ParseCsvRecords(csvContent As String, delimiter As Char) As List(Of List(Of String))
        Return BulkSenderPolicy.ParseCsvRecords(csvContent, delimiter)
    End Function

    ''' <summary>
    ''' Parses a single CSV line (preserved for backwards compatibility).
    ''' </summary>
    Public Shared Function ParseCsvLine(line As String, delimiter As Char) As List(Of String)
        Dim res = BulkSenderPolicy.ParseCsvRecords(line, delimiter, 1)
        If res.Count > 0 Then Return res(0)
        Return New List(Of String)()
    End Function

    Private Shared Function FormatCellValue(cellValue As Object) As String
        If cellValue Is Nothing OrElse IsDBNull(cellValue) Then Return String.Empty

        If TypeOf cellValue Is Double Then
            Dim d = CDbl(cellValue)
            If d = Math.Floor(d) Then
                Return CLng(d).ToString()
            End If
        End If

        Return cellValue.ToString().Trim()
    End Function
End Class
