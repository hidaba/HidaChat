Option Strict On
Option Explicit On

Imports System
Imports System.Collections.Generic
Imports System.Net
Imports System.Text
Imports System.Text.Json
Imports HidaChat.UI.Theme

''' <summary>
''' Outcome returned by the Tailscale connection error dialog.
''' </summary>
Public Enum TailscaleDialogAction
    Cancelled = 0
    Retry = 1
    OpenSettings = 2
End Enum

''' <summary>
''' Tracks per-account modal error prompt suppression and offline banner state
''' for Hermes and OpenClaw AI gateway profiles (TASK-0116).
''' </summary>
Public NotInheritable Class TailscalePromptSuppressionState
    Public Property IsSuppressed As Boolean = False
    Public Property OfflineBannerActive As Boolean = False
    Public Property LastPromptUtc As DateTime = DateTime.MinValue

    ''' <summary>
    ''' Determines whether the automatic Tailscale error dialog may be shown at the given UTC timestamp.
    ''' </summary>
    Public Function ShouldShowPrompt(nowUtc As DateTime, Optional throttleSeconds As Integer = 10) As Boolean
        If IsSuppressed Then Return False
        If LastPromptUtc <> DateTime.MinValue AndAlso (nowUtc - LastPromptUtc) < TimeSpan.FromSeconds(throttleSeconds) Then
            Return False
        End If
        Return True
    End Function

    ''' <summary>
    ''' Records the UTC timestamp when a modal error prompt was displayed.
    ''' </summary>
    Public Sub RecordPromptShown(nowUtc As DateTime)
        LastPromptUtc = nowUtc
    End Sub

    ''' <summary>
    ''' Updates suppression and offline banner state based on the user's choice in the error dialog.
    ''' </summary>
    Public Function HandleDialogResult(retryRequested As Boolean, openSettingsRequested As Boolean) As TailscaleDialogAction
        If retryRequested Then
            ResetSuppression()
            Return TailscaleDialogAction.Retry
        End If

        If openSettingsRequested Then
            IsSuppressed = False
            Return TailscaleDialogAction.OpenSettings
        End If

        IsSuppressed = True
        OfflineBannerActive = True
        Return TailscaleDialogAction.Cancelled
    End Function

    ''' <summary>
    ''' Clears prompt suppression and offline banner state after an explicit user action
    ''' (manual reload, retry button, or server URL/Tailscale configuration change).
    ''' </summary>
    Public Sub ResetSuppression()
        IsSuppressed = False
        OfflineBannerActive = False
        LastPromptUtc = DateTime.MinValue
    End Sub

    ''' <summary>
    ''' Clears suppression and banner flags once a real remote page loads successfully.
    ''' </summary>
    Public Sub MarkConnected()
        IsSuppressed = False
        OfflineBannerActive = False
        LastPromptUtc = DateTime.MinValue
    End Sub
End Class

''' <summary>
''' Pure, unit-testable helper policies for suppressing repetitive Tailscale error prompts
''' and rendering the Fluent-styled in-page Agent Offline banner for Hermes and OpenClaw tabs.
''' </summary>
Public Module TailscaleOfflinePolicy

    Public Const OfflineBannerChannelName As String = "OfflineBannerChannel"

    ''' <summary>
    ''' Returns True for transient WebView2 navigation cancellations caused by superseding navigations.
    ''' </summary>
    Public Function ShouldIgnoreWebErrorStatus(webErrorStatusName As String) As Boolean
        If String.IsNullOrWhiteSpace(webErrorStatusName) Then Return False
        Return String.Equals(webErrorStatusName.Trim(), "OperationCanceled", StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Returns True when the current WebView2 source URI represents the in-page offline banner loaded via NavigateToString.
    ''' </summary>
    Public Function IsOfflineBannerUri(uriStr As String) As Boolean
        If String.IsNullOrWhiteSpace(uriStr) Then Return False
        Return uriStr.Trim().StartsWith("about:blank", StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Validates that an IPC message originating from the injected offline banner page is strictly scoped
    ''' to AI gateway accounts while the offline banner is active and limited to OfflineBannerChannel.
    ''' </summary>
    Public Function IsAuthorizedOfflineBannerMessage(isAiGateway As Boolean, offlineBannerActive As Boolean, sourceUri As String, channel As String) As Boolean
        If Not isAiGateway OrElse Not offlineBannerActive Then Return False
        If Not String.Equals(channel, OfflineBannerChannelName, StringComparison.Ordinal) Then Return False
        If String.IsNullOrWhiteSpace(sourceUri) Then Return True
        Return sourceUri.Trim().StartsWith("about:blank", StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' Resolves the localized explanatory message shown inside the in-page offline banner.
    ''' </summary>
    Public Function ResolveBannerDetailText(loc As AppLocalizations, statusKey As String, platformDisplayName As String, serverUrl As String, Optional hostDetails As String = "") As String
        Dim effectivePlatform = If(Not String.IsNullOrWhiteSpace(platformDisplayName), platformDisplayName.Trim(), "Agent")
        Dim effectiveUrl = If(Not String.IsNullOrWhiteSpace(serverUrl), serverUrl.Trim(), "-")
        Dim effectiveHost = If(Not String.IsNullOrWhiteSpace(hostDetails), hostDetails.Trim(), effectiveUrl)

        If loc IsNot Nothing Then
            Dim args As New Dictionary(Of String, String) From {
                {"platform", effectivePlatform},
                {"url", effectiveUrl},
                {"host", effectiveHost}
            }

            Select Case statusKey
                Case "tailscale_node_unreachable"
                    Return loc.Get("agent_offline_banner_detail", args)
                Case "tailscale_tsnet_needs_login"
                    Return loc.Get("tailscale_error_tsnet_needs_login", args)
                Case "tailscale_tsnet_stopped"
                    Return loc.Get("tailscale_error_tsnet_stopped", args)
                Case "tailscale_client_disconnected"
                    Return loc.Get("tailscale_error_client_disconnected", args)
                Case "tailscale_error_tls_failure"
                    Return loc.Get("tailscale_error_tls_failure", args)
                Case Else
                    Return loc.Get("agent_offline_banner_detail_generic", args)
            End Select
        End If

        If String.Equals(statusKey, "tailscale_node_unreachable", StringComparison.Ordinal) Then
            Return $"Tailscale is connected, but the {effectivePlatform} service is not responding at the configured server URL ({effectiveUrl})."
        End If
        Return $"Unable to reach {effectivePlatform} at the configured server URL ({effectiveUrl}). Check the connection or Tailscale status and try again."
    End Function

    ''' <summary>
    ''' Builds a self-contained, theme-aware HTML document displaying the Agent Offline banner
    ''' with interactive Retry Connection and Account Settings buttons.
    ''' </summary>
    Public Function BuildOfflineBannerHtml(
        loc As AppLocalizations,
        accountName As String,
        platformDef As PlatformDefinition,
        serverUrl As String,
        statusKey As String,
        hostDetails As String,
        bridgeToken As String,
        isDark As Boolean,
        Optional accentHex As String = DesignTokens.DefaultAccentHex
    ) As String
        Dim palette = DesignTokens.GetPalette(isDark, accentHex)
        Dim platformName = If(platformDef IsNot Nothing, platformDef.DisplayName, "Agent")
        Dim platformColor = If(platformDef IsNot Nothing AndAlso DesignTokens.IsValidHexColor(platformDef.ThemeColorHex), platformDef.ThemeColorHex, palette.Accent)
        Dim platformIconPath = If(platformDef IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(platformDef.IconSvgPath), platformDef.IconSvgPath, "M12,2A10,10 0 1,0 22,12A10,10 0 0,0 12,2Z")

        Dim effAccountName = If(Not String.IsNullOrWhiteSpace(accountName), accountName.Trim(), platformName)
        Dim effServerUrl = If(Not String.IsNullOrWhiteSpace(serverUrl), serverUrl.Trim(), If(platformDef IsNot Nothing, platformDef.DefaultUrl, ""))

        Dim titleText = If(loc IsNot Nothing, loc.Get("agent_offline_banner_title"), "Agent Offline / Unreachable")
        Dim detailText = ResolveBannerDetailText(loc, statusKey, platformName, effServerUrl, hostDetails)
        Dim urlLabelText = If(loc IsNot Nothing, loc.Get("agent_offline_banner_status_label"), "Configured URL")
        Dim hintText = If(loc IsNot Nothing, loc.Get("agent_offline_banner_hint"), "Automatic connection popups are paused for this tab. Press Retry Connection or Reload (F5 / Ctrl+R) to check again.")
        Dim retryText = If(loc IsNot Nothing, loc.Get("agent_offline_banner_btn_retry"), "Retry Connection")
        Dim settingsText = If(loc IsNot Nothing, loc.Get("agent_offline_banner_btn_settings"), "Account Settings")

        Dim encTitle = WebUtility.HtmlEncode(titleText)
        Dim encDetail = WebUtility.HtmlEncode(detailText)
        Dim encAccount = WebUtility.HtmlEncode(effAccountName)
        Dim encPlatform = WebUtility.HtmlEncode(platformName)
        Dim encUrlLabel = WebUtility.HtmlEncode(urlLabelText)
        Dim encUrl = WebUtility.HtmlEncode(effServerUrl)
        Dim encHint = WebUtility.HtmlEncode(hintText)
        Dim encRetry = WebUtility.HtmlEncode(retryText)
        Dim encSettings = WebUtility.HtmlEncode(settingsText)
        Dim encIconPath = WebUtility.HtmlEncode(platformIconPath)
        Dim tokenLiteral = JsonSerializer.Serialize(If(bridgeToken, String.Empty))
        Dim channelLiteral = JsonSerializer.Serialize(OfflineBannerChannelName)
        Dim shadowCss = If(isDark, "0 18px 42px rgba(2, 6, 23, 0.55)", "0 14px 36px rgba(15, 23, 42, 0.10)")

        Dim sb As New StringBuilder()
        sb.AppendLine("<!DOCTYPE html>")
        sb.AppendLine("<html lang=""en"">")
        sb.AppendLine("<head>")
        sb.AppendLine("  <meta charset=""utf-8"">")
        sb.AppendLine("  <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">")
        sb.AppendLine("  <meta name=""hidachat-offline-banner"" content=""1"">")
        sb.AppendLine($"  <title>{encTitle}</title>")
        sb.AppendLine("  <style>")
        sb.AppendLine("    :root { color-scheme: " & If(isDark, "dark", "light") & "; }")
        sb.AppendLine("    * { box-sizing: border-box; }")
        sb.AppendLine($"    html, body {{ margin: 0; padding: 0; width: 100%; height: 100%; background: {palette.AppBackground}; color: {palette.TextPrimary}; font-family: 'Segoe UI', system-ui, -apple-system, sans-serif; }}")
        sb.AppendLine("    body { display: flex; align-items: center; justify-content: center; padding: 24px; }")
        sb.AppendLine($"    .card {{ width: 100%; max-width: 560px; background: {palette.Surface}; border: 1px solid {palette.BorderSubtle}; border-radius: 12px; box-shadow: {shadowCss}; overflow: hidden; }}")
        sb.AppendLine($"    .accent-bar {{ height: 4px; width: 100%; background: {platformColor}; }}")
        sb.AppendLine("    .card-body { padding: 28px 28px 24px 28px; }")
        sb.AppendLine("    .header { display: flex; align-items: flex-start; gap: 16px; margin-bottom: 16px; }")
        sb.AppendLine($"    .icon-wrap {{ flex: 0 0 48px; width: 48px; height: 48px; border-radius: 10px; background: {palette.WarningSubtle}; color: {palette.Warning}; display: flex; align-items: center; justify-content: center; }}")
        sb.AppendLine("    .meta { flex: 1; min-width: 0; }")
        sb.AppendLine("    .badge-row { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; margin-bottom: 6px; }")
        sb.AppendLine($"    .platform-pill {{ display: inline-flex; align-items: center; gap: 6px; padding: 3px 10px; border-radius: 999px; background: {palette.SurfaceElevated}; border: 1px solid {palette.BorderSubtle}; font-size: 12px; font-weight: 600; color: {palette.TextSecondary}; }}")
        sb.AppendLine($"    .platform-dot {{ width: 8px; height: 8px; border-radius: 50%; background: {platformColor}; display: inline-block; }}")
        sb.AppendLine($"    .account-name {{ font-size: 12.5px; color: {palette.TextMuted}; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; max-width: 260px; }}")
        sb.AppendLine($"    h1 {{ margin: 0; font-size: 20px; font-weight: 600; line-height: 1.3; color: {palette.TextPrimary}; }}")
        sb.AppendLine($"    .detail {{ margin: 0 0 18px 0; font-size: 14px; line-height: 1.55; color: {palette.TextSecondary}; }}")
        sb.AppendLine($"    .url-box {{ background: {palette.SurfaceElevated}; border: 1px solid {palette.BorderSubtle}; border-radius: 8px; padding: 10px 14px; margin-bottom: 16px; }}")
        sb.AppendLine($"    .url-label {{ font-size: 11px; font-weight: 600; text-transform: uppercase; letter-spacing: 0.04em; color: {palette.TextMuted}; margin-bottom: 4px; }}")
        sb.AppendLine($"    .url-value {{ font-family: {DesignTokens.FontFamilyMonospace}; font-size: 12.5px; color: {palette.TextPrimary}; word-break: break-all; }}")
        sb.AppendLine($"    .hint {{ margin: 0 0 22px 0; font-size: 12.5px; line-height: 1.45; color: {palette.TextMuted}; }}")
        sb.AppendLine("    .actions { display: flex; flex-wrap: wrap; gap: 10px; justify-content: flex-end; }")
        sb.AppendLine("    .btn { display: inline-flex; align-items: center; justify-content: center; gap: 8px; min-height: 38px; padding: 0 16px; border-radius: 7px; font-family: inherit; font-size: 13.5px; font-weight: 600; cursor: pointer; border: 1px solid transparent; transition: background-color 0.14s ease, border-color 0.14s ease, opacity 0.14s ease; }")
        sb.AppendLine($"    .btn:focus-visible {{ outline: 2px solid {palette.FocusRing}; outline-offset: 2px; }}")
        sb.AppendLine("    .btn:disabled { opacity: 0.65; cursor: wait; }")
        sb.AppendLine($"    .btn-primary {{ background: {palette.Accent}; color: {palette.AccentForeground}; }}")
        sb.AppendLine($"    .btn-primary:hover:not(:disabled) {{ background: {palette.AccentHover}; }}")
        sb.AppendLine($"    .btn-secondary {{ background: {palette.SurfaceElevated}; color: {palette.TextPrimary}; border-color: {palette.BorderStrong}; }}")
        sb.AppendLine($"    .btn-secondary:hover:not(:disabled) {{ background: {palette.SurfaceHover}; }}")
        sb.AppendLine("    .btn svg { width: 16px; height: 16px; flex-shrink: 0; fill: currentColor; }")
        sb.AppendLine("  </style>")
        sb.AppendLine("</head>")
        sb.AppendLine("<body data-hidachat-offline-banner=""1"">")
        sb.AppendLine("  <main class=""card"" role=""region"" aria-labelledby=""offline-title"">")
        sb.AppendLine("    <div class=""accent-bar""></div>")
        sb.AppendLine("    <div class=""card-body"">")
        sb.AppendLine("      <div class=""header"">")
        sb.AppendLine("        <div class=""icon-wrap"" aria-hidden=""true"">")
        sb.AppendLine($"          <svg viewBox=""0 0 24 24"" width=""24"" height=""24"" fill=""currentColor""><path d=""{encIconPath}""/></svg>")
        sb.AppendLine("        </div>")
        sb.AppendLine("        <div class=""meta"">")
        sb.AppendLine("          <div class=""badge-row"">")
        sb.AppendLine($"            <span class=""platform-pill""><span class=""platform-dot""></span>{encPlatform}</span>")
        sb.AppendLine($"            <span class=""account-name"" title=""{encAccount}"">{encAccount}</span>")
        sb.AppendLine("          </div>")
        sb.AppendLine($"          <h1 id=""offline-title"">{encTitle}</h1>")
        sb.AppendLine("        </div>")
        sb.AppendLine("      </div>")
        sb.AppendLine($"      <p class=""detail"">{encDetail}</p>")
        sb.AppendLine("      <div class=""url-box"">")
        sb.AppendLine($"        <div class=""url-label"">{encUrlLabel}</div>")
        sb.AppendLine($"        <div class=""url-value"">{encUrl}</div>")
        sb.AppendLine("      </div>")
        sb.AppendLine($"      <p class=""hint"">{encHint}</p>")
        sb.AppendLine("      <div class=""actions"">")
        sb.AppendLine($"        <button id=""hidachat-btn-settings"" type=""button"" class=""btn btn-secondary"">")
        sb.AppendLine("          <svg viewBox=""0 0 24 24"" aria-hidden=""true""><path d=""M12,15.5A3.5,3.5 0 0,1 8.5,12A3.5,3.5 0 0,1 12,8.5A3.5,3.5 0 0,1 15.5,12A3.5,3.5 0 0,1 12,15.5M19.43,12.97C19.47,12.65 19.5,12.33 19.5,12C19.5,11.67 19.47,11.34 19.43,11L21.54,9.37C21.73,9.22 21.78,8.95 21.66,8.73L19.66,5.27C19.54,5.05 19.27,4.96 19.05,5.05L16.56,6.05C16.04,5.66 15.5,5.32 14.87,5.07L14.5,2.42C14.46,2.18 14.25,2 14,2H10C9.75,2 9.54,2.18 9.5,2.42L9.13,5.07C8.5,5.32 7.96,5.66 7.44,6.05L4.95,5.05C4.73,4.96 4.46,5.05 4.34,5.27L2.34,8.73C2.21,8.95 2.27,9.22 2.46,9.37L4.57,11C4.53,11.34 4.5,11.67 4.5,12C4.5,12.33 4.53,12.65 4.57,12.97L2.46,14.63C2.27,14.78 2.21,15.05 2.34,15.27L4.34,18.73C4.46,18.95 4.73,19.03 4.95,18.95L7.44,17.94C7.96,18.34 8.5,18.68 9.13,18.93L9.5,21.58C9.54,21.82 9.75,22 10,22H14C14.25,22 14.46,21.82 14.5,21.58L14.87,18.93C15.5,18.67 16.04,18.34 16.56,17.94L19.05,18.95C19.27,19.03 19.54,18.95 19.66,18.73L21.66,15.27C21.78,15.05 21.73,14.78 21.54,14.63L19.43,12.97Z""/></svg>")
        sb.AppendLine($"          <span>{encSettings}</span>")
        sb.AppendLine("        </button>")
        sb.AppendLine($"        <button id=""hidachat-btn-retry"" type=""button"" class=""btn btn-primary"">")
        sb.AppendLine("          <svg viewBox=""0 0 24 24"" aria-hidden=""true""><path d=""M17.65,6.35C16.2,4.9 14.21,4 12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20C15.73,20 18.84,17.45 19.73,14H17.65C16.83,16.33 14.61,18 12,18A6,6 0 0,1 6,12A6,6 0 0,1 12,6C13.66,6 15.14,6.69 16.22,7.78L13,11H20V4L17.65,6.35Z""/></svg>")
        sb.AppendLine($"          <span>{encRetry}</span>")
        sb.AppendLine("        </button>")
        sb.AppendLine("      </div>")
        sb.AppendLine("    </div>")
        sb.AppendLine("  </main>")
        sb.AppendLine("  <script>")
        sb.AppendLine("    (function() {")
        sb.AppendLine("      'use strict';")
        sb.AppendLine("      window.__hidaOfflineBanner = true;")
        sb.AppendLine($"      var bridgeToken = {tokenLiteral};")
        sb.AppendLine($"      var channelName = {channelLiteral};")
        sb.AppendLine("      var retryBtn = document.getElementById('hidachat-btn-retry');")
        sb.AppendLine("      var settingsBtn = document.getElementById('hidachat-btn-settings');")
        sb.AppendLine("      function postAction(action) {")
        sb.AppendLine("        try {")
        sb.AppendLine("          if (window.chrome && window.chrome.webview) {")
        sb.AppendLine("            window.chrome.webview.postMessage({ channel: channelName, action: action, bridgeToken: bridgeToken });")
        sb.AppendLine("          }")
        sb.AppendLine("        } catch (err) {}")
        sb.AppendLine("      }")
        sb.AppendLine("      if (retryBtn) {")
        sb.AppendLine("        retryBtn.addEventListener('click', function() {")
        sb.AppendLine("          retryBtn.disabled = true;")
        sb.AppendLine("          postAction('retry');")
        sb.AppendLine("        });")
        sb.AppendLine("      }")
        sb.AppendLine("      if (settingsBtn) {")
        sb.AppendLine("        settingsBtn.addEventListener('click', function() {")
        sb.AppendLine("          postAction('settings');")
        sb.AppendLine("        });")
        sb.AppendLine("      }")
        sb.AppendLine("      document.addEventListener('keydown', function(e) {")
        sb.AppendLine("        if (e.key === 'F5' || ((e.ctrlKey || e.metaKey) && e.key && e.key.toLowerCase() === 'r')) {")
        sb.AppendLine("          e.preventDefault();")
        sb.AppendLine("          if (retryBtn && !retryBtn.disabled) { retryBtn.disabled = true; postAction('retry'); }")
        sb.AppendLine("        }")
        sb.AppendLine("      });")
        sb.AppendLine("    })();")
        sb.AppendLine("  </script>")
        sb.AppendLine("</body>")
        sb.AppendLine("</html>")
        Return sb.ToString()
    End Function

End Module
