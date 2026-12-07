Option Explicit On
Option Strict On

Imports System
Imports System.ComponentModel
Imports System.Linq
Imports System.Windows
Imports System.Windows.Controls
Imports HidaChat.UI.Icons
Imports HidaChat.UI.Theme

''' <summary>
''' Fluent Design modal dialog allowing explicit user selection of a CSV delimiter when autodetection is ambiguous (TASK-0084).
''' </summary>
Public Class CsvDelimiterDialog
    Inherits Window

    Private ReadOnly _csvContent As String = String.Empty
    Private _isInitializing As Boolean = True

    ''' <summary>
    ''' Gets the delimiter chosen by the user when DialogResult is True.
    ''' </summary>
    Public Property SelectedDelimiter As Char = ","c

    ''' <summary>
    ''' Parameterless constructor preserved for Visual Studio XAML Designer compatibility.
    ''' </summary>
    Public Sub New()
        InitializeComponent()
        If Not DesignerProperties.GetIsInDesignMode(Me) Then
            ThemeManager.Instance.RegisterWindow(Me)
            IconPath.Data = IconManager.GetGeometry(IconKey.Warning)
        End If
        _isInitializing = False
    End Sub

    ''' <summary>
    ''' Initializes the dialog for a specific ambiguous CSV file and its precomputed delimiter analysis.
    ''' </summary>
    Public Sub New(fileName As String, csvContent As String, analysis As CsvDelimiterAnalysis)
        Me.New()
        _csvContent = If(csvContent, String.Empty)

        ApplyLocalization(fileName)

        Dim defaultDelim = If(analysis IsNot Nothing, analysis.DetectedDelimiter, ","c)
        _isInitializing = True
        SelectDelimiterItem(defaultDelim)
        _isInitializing = False

        UpdatePreview()
    End Sub

    Protected Overrides Sub OnClosed(e As EventArgs)
        If Not DesignerProperties.GetIsInDesignMode(Me) Then
            ThemeManager.Instance.UnregisterWindow(Me)
        End If
        MyBase.OnClosed(e)
    End Sub

    Private Sub ApplyLocalization(fileName As String)
        Dim titleText = AppLocalizations.GetText("bulk_csv_ambiguous_title", "Select CSV Separator")
        Me.Title = titleText
        TxtTitle.Text = titleText

        Dim msgTemplate = AppLocalizations.GetText(
            "bulk_csv_ambiguous_message",
            "The CSV separator in '{file}' is ambiguous. Please select which separator should be used to parse the columns:"
        )
        TxtMessage.Text = msgTemplate.Replace("{file}", If(fileName, String.Empty))

        TxtDelimiterLabel.Text = AppLocalizations.GetText("bulk_csv_delimiter_label", "CSV separator:")
        ItemComma.Content = AppLocalizations.GetText("bulk_csv_delimiter_comma", "Comma (,)")
        ItemSemicolon.Content = AppLocalizations.GetText("bulk_csv_delimiter_semicolon", "Semicolon (;)")
        ItemTab.Content = AppLocalizations.GetText("bulk_csv_delimiter_tab", "Tab (\t)")
        TxtPreviewLabel.Text = AppLocalizations.GetText("bulk_csv_preview_label", "Column preview (first row):")
        BtnCancel.Content = AppLocalizations.GetText("cancel", "Cancel")
    End Sub

    Private Sub SelectDelimiterItem(delimiter As Char)
        Select Case delimiter
            Case ";"c
                ComboDelimiter.SelectedItem = ItemSemicolon
            Case ControlChars.Tab
                ComboDelimiter.SelectedItem = ItemTab
            Case Else
                ComboDelimiter.SelectedItem = ItemComma
        End Select
    End Sub

    Private Function GetCurrentDelimiter() As Char
        Dim selected = TryCast(ComboDelimiter.SelectedItem, ComboBoxItem)
        Dim tagVal = If(selected?.Tag?.ToString(), ",")
        Select Case tagVal
            Case ";"
                Return ";"c
            Case "TAB"
                Return ControlChars.Tab
            Case Else
                Return ","c
        End Select
    End Function

    Private Sub UpdatePreview()
        Dim delim = GetCurrentDelimiter()
        SelectedDelimiter = delim

        Dim rows = BulkSenderPolicy.ParseCsvRecords(_csvContent, delim, 1)
        Dim firstRow = If(rows.Count > 0, rows(0), New List(Of String)())
        Dim colCount = firstRow.Count

        Dim colsFmt = AppLocalizations.GetText("bulk_csv_candidate_columns", "{cols} columns detected")
        TxtColumnsCount.Text = colsFmt.Replace("{cols}", colCount.ToString())

        If colCount = 0 Then
            TxtPreviewValues.Text = "-"
        Else
            Dim formattedCols = firstRow.Take(8).Select(Function(v, idx) $"[{idx + 1}] {v.Replace(vbCrLf, " ").Replace(vbLf, " ")}")
            TxtPreviewValues.Text = String.Join("  |  ", formattedCols)
        End If
    End Sub

    Private Sub ComboDelimiter_SelectionChanged(sender As Object, e As SelectionChangedEventArgs)
        If _isInitializing OrElse Not Me.IsLoaded Then Return
        UpdatePreview()
    End Sub

    Private Sub BtnConfirm_Click(sender As Object, e As RoutedEventArgs)
        SelectedDelimiter = GetCurrentDelimiter()
        Me.DialogResult = True
        Me.Close()
    End Sub

    Private Sub BtnCancel_Click(sender As Object, e As RoutedEventArgs)
        Me.DialogResult = False
        Me.Close()
    End Sub
End Class
