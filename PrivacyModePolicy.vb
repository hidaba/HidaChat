Option Strict On
Option Explicit On

Imports System
Imports System.Text
Imports System.Text.Json

''' <summary>
''' Builds platform-aware CSS rules and idempotent JavaScript injection payloads
''' for Privacy Mode / Anti-Snooping (blur mode with smooth hover reveal).
''' </summary>
Public Module PrivacyModePolicy

    ''' <summary>DOM id of the injected privacy blur style element.</summary>
    Public Const StyleElementId As String = "hidachat-privacy-blur-css"

    ''' <summary>Root HTML attribute set while Privacy Mode is active.</summary>
    Public Const RootAttributeName As String = "data-hidachat-privacy"

    ''' <summary>Default CSS blur radius in pixels.</summary>
    Public Const DefaultBlurPx As Integer = 5

    ''' <summary>Minimum allowed CSS blur radius in pixels.</summary>
    Public Const MinBlurPx As Integer = 1

    ''' <summary>Maximum allowed CSS blur radius in pixels.</summary>
    Public Const MaxBlurPx As Integer = 24

    ''' <summary>
    ''' Returns the platform-specific CSS selectors whose content should be blurred
    ''' while Privacy Mode is active and revealed smoothly on pointer hover.
    ''' </summary>
    Public Function GetBlurSelectors(platform As ChatPlatform) As IReadOnlyList(Of String)
        Select Case platform
            Case ChatPlatform.WhatsApp
                Return New String() {
                    "#pane-side [role=""listitem""]",
                    "#pane-side [data-testid=""cell-frame-container""]",
                    "#main header [data-testid=""conversation-info-header-chat-title""]",
                    "#main header span[title]",
                    "#main header span[dir=""auto""]",
                    "#main header img",
                    "#main [data-testid=""msg-container""]",
                    "#main .message-in",
                    "#main .message-out",
                    "[data-testid=""media-canvas""]",
                    "[data-testid=""media-viewer-modal""] img",
                    "[data-testid=""media-viewer-modal""] video",
                    "[data-testid=""chat-info-drawer""] section"
                }

            Case ChatPlatform.Telegram
                Return New String() {
                    ".chatlist-chat",
                    ".Chat",
                    "#LeftColumn .ListItem",
                    ".chat-info .peer-title",
                    ".chat-info .avatar",
                    ".ChatInfo .title",
                    ".ChatInfo .Avatar",
                    ".bubble",
                    ".Message",
                    ".media-viewer-whole img",
                    ".media-viewer-whole video",
                    ".MediaViewer img",
                    ".MediaViewer video"
                }

            Case ChatPlatform.Discord
                Return New String() {
                    "[class*=""privateChannels""] [class*=""channel""]",
                    "[class*=""membersWrap""] [class*=""member""]",
                    "[class*=""panels""] [class*=""avatarWrapper""]",
                    "section[class*=""title""] [class*=""titleWrapper""]",
                    "section[class*=""title""] [class*=""nicknames""]",
                    "[id^=""chat-messages-""]",
                    "[class*=""imageWrapper""]",
                    "[class*=""mediaAttachmentsContainer""]",
                    "main video"
                }

            Case ChatPlatform.OpenClaw, ChatPlatform.Hermes
                Return New String() {
                    "aside li",
                    "aside a",
                    "nav [role=""listitem""]",
                    "[class*=""sidebar""] [class*=""item""]",
                    "[class*=""conversation""]",
                    "[class*=""message""]",
                    "[data-message-id]",
                    "article",
                    "main img",
                    "main video"
                }

            Case Else
                Return New String() {
                    "[role=""listitem""]",
                    "article",
                    "main img",
                    "main video"
                }
        End Select
    End Function

    ''' <summary>
    ''' Builds the CSS stylesheet that blurs messages, sidebar previews, media,
    ''' and contact names with a smooth reveal transition on hover.
    ''' </summary>
    Public Function BuildPrivacyCss(platform As ChatPlatform, Optional blurPx As Integer = DefaultBlurPx) As String
        Dim clampedPx = Math.Clamp(blurPx, MinBlurPx, MaxBlurPx)
        Dim selectors = GetBlurSelectors(platform)

        Dim sb As New StringBuilder()
        sb.AppendLine("/* HidaChat Privacy Mode (Anti-Snooping Blur Shield) */")

        ' Blurred state with smooth GPU-friendly filter transition
        For i As Integer = 0 To selectors.Count - 1
            sb.Append(selectors(i))
            If i < selectors.Count - 1 Then
                sb.AppendLine(",")
            Else
                sb.AppendLine(" {")
            End If
        Next
        sb.AppendLine($"  filter: blur({clampedPx}px) !important;")
        sb.AppendLine("  transition: filter 0.2s ease-in-out !important;")
        sb.AppendLine("}")

        ' Reveal smoothly on pointer hover
        For i As Integer = 0 To selectors.Count - 1
            sb.Append(selectors(i))
            sb.Append(":hover")
            If i < selectors.Count - 1 Then
                sb.AppendLine(",")
            Else
                sb.AppendLine(" {")
            End If
        Next
        sb.AppendLine("  filter: none !important;")
        sb.AppendLine("}")

        Return sb.ToString()
    End Function

    ''' <summary>
    ''' Generates an idempotent JavaScript snippet that injects or removes the
    ''' Privacy Mode CSS stylesheet inside a WebView2 document.
    ''' </summary>
    Public Function GetPrivacyModeScript(platform As ChatPlatform, enabled As Boolean, Optional blurPx As Integer = DefaultBlurPx) As String
        Dim css = If(enabled, BuildPrivacyCss(platform, blurPx), String.Empty)
        Dim jsonCss = JsonSerializer.Serialize(css)
        Dim jsonStyleId = JsonSerializer.Serialize(StyleElementId)
        Dim jsonAttr = JsonSerializer.Serialize(RootAttributeName)
        Dim isEnabled = If(enabled, "true", "false")

        Return "(function() {" & vbCrLf &
               "  try {" & vbCrLf &
               "    var styleId = " & jsonStyleId & ";" & vbCrLf &
               "    var attrName = " & jsonAttr & ";" & vbCrLf &
               "    var enabled = " & isEnabled & ";" & vbCrLf &
               "    var styleEl = document.getElementById(styleId);" & vbCrLf &
               "    if (!enabled) {" & vbCrLf &
               "      if (styleEl && styleEl.parentNode) { styleEl.parentNode.removeChild(styleEl); }" & vbCrLf &
               "      if (document.documentElement) { document.documentElement.removeAttribute(attrName); }" & vbCrLf &
               "      return;" & vbCrLf &
               "    }" & vbCrLf &
               "    var css = " & jsonCss & ";" & vbCrLf &
               "    if (!styleEl) {" & vbCrLf &
               "      styleEl = document.createElement('style');" & vbCrLf &
               "      styleEl.id = styleId;" & vbCrLf &
               "      (document.head || document.documentElement).appendChild(styleEl);" & vbCrLf &
               "    }" & vbCrLf &
               "    styleEl.textContent = css;" & vbCrLf &
               "    if (document.documentElement) { document.documentElement.setAttribute(attrName, 'true'); }" & vbCrLf &
               "  } catch(e) {" & vbCrLf &
               "    console.error('[PrivacyMode] Injection error:', e);" & vbCrLf &
               "  }" & vbCrLf &
               "})();"
    End Function

End Module
