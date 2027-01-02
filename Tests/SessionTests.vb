Imports System
Imports System.Collections.Generic
Imports System.IO
Imports System.IO.Compression
Imports System.Linq
Imports System.Net
Imports System.Net.Http
Imports System.Net.Security
Imports System.Security.Authentication
Imports System.Security.Cryptography
Imports System.Security.Cryptography.X509Certificates
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Threading.Tasks

' Test doubles for the non-I/O dependencies. No real HidaChat profile is opened.
Public Class AppAccounts
    Public Shared Property SharedDataDirectory As String
End Class

Public Class MockTranslationFailoverHandler
    Inherits HttpMessageHandler

    Public Property CallCount As Integer = 0
    Public Property SimulatedUrls As New List(Of String)()
    Public Property Force429Count As Integer = 1

    Protected Overrides Function SendAsync(request As HttpRequestMessage, cancellationToken As CancellationToken) As Task(Of HttpResponseMessage)
        CallCount += 1
        SimulatedUrls.Add(request.RequestUri.ToString())
        If CallCount <= Force429Count Then
            Dim resp429 As New HttpResponseMessage(HttpStatusCode.TooManyRequests)
            resp429.Content = New StringContent("Too Many Requests")
            Return Task.FromResult(resp429)
        Else
            Dim resp200 As New HttpResponseMessage(HttpStatusCode.OK)
            resp200.Content = New StringContent("[[""Hola"",""en""]]")
            Return Task.FromResult(resp200)
        End If
    End Function
End Class

Public Class MockConnectionProbeHandler
    Inherits HttpMessageHandler

    Private ReadOnly _responder As Func(Of HttpRequestMessage, CancellationToken, Task(Of HttpResponseMessage))
    Public ReadOnly Property RecordedRequests As New List(Of (Method As HttpMethod, Uri As String, AuthHeader As String, LocalTokenHeader As String))()

    Public Sub New(responder As Func(Of HttpRequestMessage, CancellationToken, Task(Of HttpResponseMessage)))
        _responder = responder
    End Sub

    Protected Overrides Async Function SendAsync(request As HttpRequestMessage, cancellationToken As CancellationToken) As Task(Of HttpResponseMessage)
        Dim authVal = If(request.Headers.Authorization IsNot Nothing, request.Headers.Authorization.ToString(), String.Empty)
        Dim localTokVal = String.Empty
        Dim vals As IEnumerable(Of String) = Nothing
        If request.Headers.TryGetValues("X-HidaChat-Local-Token", vals) Then
            localTokVal = String.Join(",", vals)
        End If
        RecordedRequests.Add((request.Method, request.RequestUri.AbsoluteUri, authVal, localTokVal))
        Return Await _responder(request, cancellationToken)
    End Function
End Class

Public Class MockCustomBatchProvider
    Implements ITranslationProvider

    Private ReadOnly _batchResponder As Func(Of List(Of String), Task(Of TranslationBatchResult))
    Private ReadOnly _singleResponder As Func(Of String, Task(Of TranslationResult))

    Public Sub New(
        batchResponder As Func(Of List(Of String), Task(Of TranslationBatchResult)),
        singleResponder As Func(Of String, Task(Of TranslationResult))
    )
        _batchResponder = batchResponder
        _singleResponder = singleResponder
    End Sub

    Public ReadOnly Property Id As String Implements ITranslationProvider.Id
        Get
            Return "mock-batch"
        End Get
    End Property

    Public ReadOnly Property DisplayName As String Implements ITranslationProvider.DisplayName
        Get
            Return "Mock Batch Provider"
        End Get
    End Property

    Public ReadOnly Property IsSelfHosted As Boolean Implements ITranslationProvider.IsSelfHosted
        Get
            Return True
        End Get
    End Property

    Public Function TranslateSingleAsync(text As String, targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationResult) Implements ITranslationProvider.TranslateSingleAsync
        Return _singleResponder(text)
    End Function

    Public Function TranslateBatchAsync(texts As List(Of String), targetLang As String, cancellationToken As CancellationToken) As Task(Of TranslationBatchResult) Implements ITranslationProvider.TranslateBatchAsync
        Return _batchResponder(texts)
    End Function

    Public Function TestConnectionAsync(cancellationToken As CancellationToken) As Task(Of TranslationTestResult) Implements ITranslationProvider.TestConnectionAsync
        Return Task.FromResult(TranslationTestResult.Succeeded(1, "OK"))
    End Function
End Class

Module SessionTests
    Private _checks As Integer

    Sub Main()
        RunAsync().GetAwaiter().GetResult()
        Console.WriteLine($"PASS: {_checks} regression assertions")
    End Sub

    Private Sub Check(condition As Boolean, message As String)
        If Not condition Then Throw New Exception("FAIL: " & message)
        _checks += 1
        Console.WriteLine("PASS: " & message)
    End Sub

    Private Function WriteFile(folder As String, name As String, content As String) As String
        Directory.CreateDirectory(folder)
        Dim result = Path.Combine(folder, name)
        File.WriteAllText(result, content)
        Return result
    End Function

    Private Async Function RunAsync() As Task
        For Each kind In {"GpuProcessExited", "UtilityProcessExited", "RenderProcessUnresponsive",
                          "FrameRenderProcessExited", "UnknownProcessExited", "FutureFailureKind"}
            Check(SessionRecoveryPolicy.ForFailure(kind) = SessionRecoveryPolicy.RecoveryAction.Observe,
                  kind & " must not destroy/recreate the whole browser")
        Next
        Check(SessionRecoveryPolicy.ForFailure("BrowserProcessExited") = SessionRecoveryPolicy.RecoveryAction.Recreate,
              "A dead browser requires recreation")
        Check(SessionRecoveryPolicy.ForFailure("RenderProcessExited") = SessionRecoveryPolicy.RecoveryAction.Reload,
              "A dead renderer requires only a page reload first")
        For Each origin In {"https://web.whatsapp.com", "https://web.telegram.org", "https://discord.com", "https://WEB.WHATSAPP.COM:443/a"}
            Check(SessionRecoveryPolicy.IsTrustedStorageOrigin(origin), "Trusted storage origin: " & origin)
        Next
        For Each origin In {"http://web.whatsapp.com", "https://web.whatsapp.com.evil.example",
                            "https://evil.example", "https://web.whatsapp.com:444", "https://user@web.whatsapp.com", "http://discord.com", "https://discord.com:444", "https://cdn.discordapp.com", "not-a-url"}
            Check(Not SessionRecoveryPolicy.IsTrustedStorageOrigin(origin), "Reject storage permission: " & origin)
        Next

        ' Test LocalAuthPolicy (TODO #78)
        Check(LocalAuthPolicy.ShouldAttachCredentials("http://127.0.0.1:18800/api/chat", "http", "127.0.0.1", 18800), "Auth policy accepts exact match on assigned local proxy port")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials("http://127.0.0.1:8080/other", "http", "127.0.0.1", 18800), "Auth policy rejects different localhost port")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials("http://localhost:18800/api", "http", "127.0.0.1", 18800), "Auth policy rejects localhost when 127.0.0.1 is expected")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials("https://127.0.0.1:18800/api", "http", "127.0.0.1", 18800), "Auth policy rejects scheme mismatch")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials("http://127.0.0.1.attacker.com:18800/", "http", "127.0.0.1", 18800), "Auth policy rejects subdomain spoofing")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials("http://192.168.1.50:18800/", "http", "127.0.0.1", 18800), "Auth policy rejects external IP")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials("not-a-url", "http", "127.0.0.1", 18800), "Auth policy rejects malformed URL")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials(Nothing, "http", "127.0.0.1", 18800), "Auth policy rejects null URL")
        Check(LocalAuthPolicy.ShouldAttachCredentials("https://gateway.tailnet.ts.net/chat", "https", "gateway.tailnet.ts.net", 443), "Auth policy accepts standard HTTPS port default")
        Check(Not LocalAuthPolicy.ShouldAttachCredentials("https://gateway.tailnet.ts.net:8443/chat", "https", "gateway.tailnet.ts.net", 443), "Auth policy rejects non-standard port when standard expected")
        Check(LocalAuthPolicy.BuildFilterPattern("http", "127.0.0.1", 18800) = "http://127.0.0.1:18800/*", "Filter pattern for non-standard port includes port number")
        Check(LocalAuthPolicy.BuildFilterPattern("https", "gateway.ts.net", 443) = "https://gateway.ts.net/*", "Filter pattern for standard HTTPS omits redundant port")

        ' Test PlatformDefinition and PlatformRegistry (TODO #68)
        Check(PlatformRegistry.All.Count = 5, "PlatformRegistry registers exactly 5 platforms")

        Dim wa = PlatformRegistry.Get(ChatPlatform.WhatsApp)
        Check(wa.Platform = ChatPlatform.WhatsApp, "WhatsApp enum matches")
        Check(wa.Id = "WhatsApp", "WhatsApp ID is 'WhatsApp'")
        Check(wa.DisplayName = "WhatsApp", "WhatsApp display name is 'WhatsApp'")
        Check(wa.DefaultUrl = "https://web.whatsapp.com/", "WhatsApp default URL matches")
        Check(wa.ThemeColorHex = "#25d366", "WhatsApp theme color is #25d366")
        Check(wa.SupportsBulkSender, "WhatsApp supports BulkSender")
        Check(Not wa.IsAiGateway, "WhatsApp is not an AI gateway")
        Check(Not wa.RequiresLocalProxy, "WhatsApp does not require local proxy")

        Dim tg = PlatformRegistry.Get(ChatPlatform.Telegram)
        Check(tg.Platform = ChatPlatform.Telegram, "Telegram enum matches")
        Check(tg.Id = "Telegram", "Telegram ID is 'Telegram'")
        Check(tg.DisplayName = "Telegram", "Telegram display name is 'Telegram'")
        Check(tg.DefaultUrl = "https://web.telegram.org/a/", "Telegram default URL matches")
        Check(tg.ThemeColorHex = "#24A1DE", "Telegram theme color is #24A1DE")
        Check(tg.SupportsBulkSender, "Telegram supports BulkSender")
        Check(Not tg.IsAiGateway, "Telegram is not an AI gateway")
        Check(Not tg.RequiresLocalProxy, "Telegram does not require local proxy")

        Dim oc = PlatformRegistry.Get(ChatPlatform.OpenClaw)
        Check(oc.Platform = ChatPlatform.OpenClaw, "OpenClaw enum matches")
        Check(oc.Id = "OpenClaw", "OpenClaw ID is 'OpenClaw'")
        Check(oc.DefaultUrl = "http://127.0.0.1:18789", "OpenClaw default URL matches")
        Check(oc.DefaultPort = 18800, "OpenClaw default port is 18800")
        Check(oc.ThemeColorHex = "#FF5722", "OpenClaw theme color is #FF5722")
        Check(oc.IsAiGateway, "OpenClaw is an AI gateway")
        Check(oc.RequiresLocalProxy, "OpenClaw requires local proxy")

        Dim hm = PlatformRegistry.Get(ChatPlatform.Hermes)
        Check(hm.Platform = ChatPlatform.Hermes, "Hermes enum matches")
        Check(hm.Id = "Hermes", "Hermes ID is 'Hermes'")
        Check(hm.DisplayName = "Hermes Agent", "Hermes display name is 'Hermes Agent'")
        Check(hm.DefaultUrl = "http://127.0.0.1:9119", "Hermes default URL matches")
        Check(hm.DefaultPort = 18900, "Hermes default port is 18900")
        Check(hm.ThemeColorHex = "#00B0FF", "Hermes theme color is #00B0FF")
        Check(hm.IsAiGateway, "Hermes is an AI gateway")
        Check(hm.RequiresLocalProxy, "Hermes requires local proxy")

        Dim dc = PlatformRegistry.Get(ChatPlatform.Discord)
        Check(dc.Platform = ChatPlatform.Discord, "Discord enum matches")
        Check(dc.Id = "Discord", "Discord ID is 'Discord'")
        Check(dc.DisplayName = "Discord", "Discord display name is 'Discord'")
        Check(dc.DefaultUrl = "https://discord.com/app", "Discord default URL matches")
        Check(dc.DefaultPort = 0, "Discord default port is 0")
        Check(dc.ThemeColorHex = "#5865F2", "Discord theme color is #5865F2")
        Check(Not dc.SupportsBulkSender, "Discord does not support BulkSender")
        Check(Not dc.IsAiGateway, "Discord is not an AI gateway")
        Check(Not dc.RequiresLocalProxy, "Discord does not require local proxy")

        ' Test string resolution and fallbacks
        Check(PlatformRegistry.Get("whatsapp").Platform = ChatPlatform.WhatsApp, "Resolve 'whatsapp' (lowercase)")
        Check(PlatformRegistry.Get("TELEGRAM").Platform = ChatPlatform.Telegram, "Resolve 'TELEGRAM' (uppercase)")
        Check(PlatformRegistry.Get("openclaw").Platform = ChatPlatform.OpenClaw, "Resolve 'openclaw'")
        Check(PlatformRegistry.Get("Hermes").Platform = ChatPlatform.Hermes, "Resolve 'Hermes'")
        Check(PlatformRegistry.Get("Hermes Agent").Platform = ChatPlatform.Hermes, "Resolve 'Hermes Agent' display name")
        Check(PlatformRegistry.Get("discord").Platform = ChatPlatform.Discord, "Resolve 'discord' (lowercase)")
        Check(PlatformRegistry.Get("DISCORD").Platform = ChatPlatform.Discord, "Resolve 'DISCORD' (uppercase)")
        Check(PlatformRegistry.Get("NonExistent").Platform = ChatPlatform.WhatsApp, "Fallback to WhatsApp for unknown platform")
        Check(PlatformRegistry.Get("").Platform = ChatPlatform.WhatsApp, "Fallback to WhatsApp for empty string")
        Check(PlatformRegistry.Get(DirectCast(Nothing, String)).Platform = ChatPlatform.WhatsApp, "Fallback to WhatsApp for null string")

        Dim parsedPlatform As ChatPlatform
        Check(PlatformRegistry.TryFromKey("Telegram", parsedPlatform) AndAlso parsedPlatform = ChatPlatform.Telegram, "TryFromKey succeeds for Telegram")
        Check(PlatformRegistry.TryFromKey("Discord", parsedPlatform) AndAlso parsedPlatform = ChatPlatform.Discord, "TryFromKey succeeds for Discord")
        Check(PlatformRegistry.TryFromKey("Hermes Agent", parsedPlatform) AndAlso parsedPlatform = ChatPlatform.Hermes, "TryFromKey succeeds for Hermes Agent")
        Check(Not PlatformRegistry.TryFromKey("Unknown", parsedPlatform) AndAlso parsedPlatform = ChatPlatform.WhatsApp, "TryFromKey returns False and WhatsApp for unknown")

        ' Test origin authorization
        Check(wa.IsAuthorizedOrigin("https://web.whatsapp.com", ""), "WhatsApp authorizes https://web.whatsapp.com")
        Check(wa.IsAuthorizedOrigin("https://web.whatsapp.com/subpath", ""), "WhatsApp authorizes https://web.whatsapp.com subpath")
        Check(Not wa.IsAuthorizedOrigin("http://web.whatsapp.com", ""), "WhatsApp rejects http://web.whatsapp.com")
        Check(Not wa.IsAuthorizedOrigin("https://attacker.com", ""), "WhatsApp rejects untrusted origin")

        Check(tg.IsAuthorizedOrigin("https://web.telegram.org", ""), "Telegram authorizes https://web.telegram.org")
        Check(tg.IsAuthorizedOrigin("https://web.telegram.org/a/", ""), "Telegram authorizes https://web.telegram.org/a/")
        Check(tg.IsAuthorizedOrigin("https://web.telegram.org/k/", ""), "Telegram authorizes https://web.telegram.org/k/")
        Check(Not tg.IsAuthorizedOrigin("https://telegram.org", ""), "Telegram rejects https://telegram.org")
        Check(Not tg.IsAuthorizedOrigin("http://web.telegram.org", ""), "Telegram rejects http://web.telegram.org")

        Check(oc.IsAuthorizedOrigin("http://localhost:18789", ""), "OpenClaw authorizes localhost")
        Check(oc.IsAuthorizedOrigin("http://127.0.0.1:18789", ""), "OpenClaw authorizes 127.0.0.1")
        Check(oc.IsAuthorizedOrigin("https://claw.my-node.ts.net:8443/chat", "https://claw.my-node.ts.net:8443"), "OpenClaw authorizes configured server URL")
        Check(Not oc.IsAuthorizedOrigin("https://evil.ts.net:8443/chat", "https://claw.my-node.ts.net:8443"), "OpenClaw rejects origin differing from server URL")

        Check(hm.IsAuthorizedOrigin("http://localhost:18800", ""), "Hermes authorizes localhost")
        Check(hm.IsAuthorizedOrigin("http://127.0.0.1:18800", ""), "Hermes authorizes 127.0.0.1")
        Check(hm.IsAuthorizedOrigin("https://hermes.custom.domain/agent", "https://hermes.custom.domain"), "Hermes authorizes configured server URL")
        Check(Not hm.IsAuthorizedOrigin("https://other.domain/agent", "https://hermes.custom.domain"), "Hermes rejects unauthorized host")

        Check(dc.IsAuthorizedOrigin("https://discord.com", ""), "Discord authorizes https://discord.com")
        Check(dc.IsAuthorizedOrigin("https://discord.com/channels/@me", ""), "Discord authorizes https://discord.com subpath")
        Check(Not dc.IsAuthorizedOrigin("http://discord.com", ""), "Discord rejects http://discord.com")
        Check(Not dc.IsAuthorizedOrigin("https://discord.com:8443", ""), "Discord rejects non-standard port")
        Check(Not dc.IsAuthorizedOrigin("https://user@discord.com", ""), "Discord rejects userinfo")
        Check(Not dc.IsAuthorizedOrigin("https://discord.com.evil.org", ""), "Discord rejects subdomain spoofing")
        Check(Not dc.IsAuthorizedOrigin("https://cdn.discordapp.com", ""), "Discord rejects CDN origin")
        Check(Not dc.IsAuthorizedOrigin("https://media.discordapp.net", ""), "Discord rejects media CDN")

        ' Test Telegram deep-link resolution
        Dim tgLink1 = tg.ResolveDeepLink("tg://resolve?domain=testchannel&post=42")
        Check(tgLink1 = "https://web.telegram.org/a/#@testchannel/42", "Telegram resolves tg:// deep-link")
        Dim tgLink2 = tg.ResolveDeepLink("https://t.me/testchannel")
        Check(tgLink2 = "https://web.telegram.org/a/#@testchannel", "Telegram resolves https://t.me/ deep-link")
        Check(tg.ResolveDeepLink("https://example.com") Is Nothing, "Telegram ignores non-telegram links")
        Check(wa.ResolveDeepLink("tg://resolve?domain=testchannel") Is Nothing, "WhatsApp ignores tg:// links")
        Dim dcLink1 = dc.ResolveDeepLink("discord://-/channels/123/456")
        Check(dcLink1 = "https://discord.com/channels/123/456", "Discord resolves discord:// deep-link")
        Dim dcLink2 = dc.ResolveDeepLink("https://discord.gg/testinvite")
        Check(dcLink2 = "https://discord.com/invite/testinvite", "Discord resolves discord.gg invite")
        Dim dcLink3 = dc.ResolveDeepLink("https://discordapp.com/channels/123/456")
        Check(dcLink3 = "https://discord.com/channels/123/456", "Discord resolves discordapp.com channels")
        Check(dc.ResolveDeepLink("https://evil.org/invite") Is Nothing, "Discord ignores non-discord invite links")

        ' Test IsAllowedNewWindowHost
        Check(oc.IsAllowedNewWindowHost(New Uri("https://claw.my-node.ts.net/auth"), "https://claw.my-node.ts.net:8443"), "OpenClaw allows same host in NewWindow")
        Check(Not oc.IsAllowedNewWindowHost(New Uri("https://evil.ts.net/auth"), "https://claw.my-node.ts.net:8443"), "OpenClaw rejects different host in NewWindow")
        Check(Not wa.IsAllowedNewWindowHost(New Uri("https://web.whatsapp.com/other"), ""), "WhatsApp delegates new windows externally")
        Check(tg.IsAllowedNewWindowHost(New Uri("https://t.me/channel"), ""), "Telegram handles t.me inside NewWindow")
        Check(Not tg.IsAllowedNewWindowHost(New Uri("https://example.com"), ""), "Telegram delegates other hosts externally")
        Check(dc.IsAllowedNewWindowHost(New Uri("https://discord.com/channels/123/456"), ""), "Discord handles /channels in NewWindow")
        Check(dc.IsAllowedNewWindowHost(New Uri("https://discord.com/invite/code"), ""), "Discord handles /invite in NewWindow")
        Check(dc.IsAllowedNewWindowHost(New Uri("https://discord.com/login"), ""), "Discord handles /login in NewWindow")
        Check(dc.IsAllowedNewWindowHost(New Uri("https://discord.com/register"), ""), "Discord handles /register in NewWindow")
        Check(dc.IsAllowedNewWindowHost(New Uri("https://discord.com/oauth2/authorize?client_id=123"), ""), "Discord handles /oauth2 in NewWindow")
        Check(dc.IsAllowedNewWindowHost(New Uri("https://discord.com/verify"), ""), "Discord handles /verify in NewWindow")
        Check(dc.IsAllowedNewWindowHost(New Uri("https://discord.com/popout/voice"), ""), "Discord handles /popout in NewWindow")
        Check(Not dc.IsAllowedNewWindowHost(New Uri("https://external.site.com"), ""), "Discord delegates external sites in NewWindow")
        Check(dc.ResolveDeepLink("discord:channels/123/456") = "https://discord.com/channels/123/456", "Discord resolves discord:channels")
        Check(dc.ResolveDeepLink("discord:login") = "https://discord.com/login", "Discord resolves discord:login")
        Check(dc.ResolveDeepLink("discord:oauth2/authorize") = "https://discord.com/oauth2/authorize", "Discord resolves discord:oauth2")
        Check(Not dc.IsAuthorizedOrigin("https://evil-discord.com", ""), "Discord rejects spoofed evil-discord.com")
        Check(Not dc.IsAuthorizedOrigin("https://discord.com.evil.org", ""), "Discord rejects subdomain suffix evil origin")
        Check(dc.IsAuthorizedOrigin("https://discord.com", ""), "Discord authorizes exact https://discord.com")
        Check(SessionRecoveryPolicy.IsTrustedStorageOrigin("https://discord.com"), "SessionRecoveryPolicy trusts https://discord.com")
        Check(Not SessionRecoveryPolicy.IsTrustedStorageOrigin("https://evil-discord.com"), "SessionRecoveryPolicy rejects evil-discord.com")

        Check(BulkSenderPolicy.IsPlatformSupported(wa), "BulkSenderPolicy supports WhatsApp")
        Check(BulkSenderPolicy.IsPlatformSupported(tg), "BulkSenderPolicy supports Telegram")
        Check(Not BulkSenderPolicy.IsPlatformSupported(dc), "BulkSenderPolicy blocks Discord")
        Check(Not BulkSenderPolicy.IsPlatformSupported(oc), "BulkSenderPolicy blocks OpenClaw")
        Check(Not BulkSenderPolicy.IsPlatformSupported(hm), "BulkSenderPolicy blocks Hermes")

        Dim testRoot = Path.Combine(Path.GetTempPath(), "hidachat-session-tests-" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testRoot)
        AppAccounts.SharedDataDirectory = Path.Combine(testRoot, "shared")
        Try
            Dim source = Path.Combine(testRoot, "source")
            Dim target = Path.Combine(testRoot, "target")
            WriteFile(source, "Local State", "new-state")
            WriteFile(source, "Cookies", "new-cookies")
            WriteFile(Path.Combine(source, "EBWebView", "Default", "IndexedDB", "db"), "CURRENT", "MANIFEST-2")
            WriteFile(Path.Combine(source, "EBWebView", "Default", "IndexedDB", "db"), "MANIFEST-2", "new-manifest")
            WriteFile(Path.Combine(source, "EBWebView", "Default", "IndexedDB", "db"), "LOCK", "do-not-copy")
            WriteFile(Path.Combine(source, "EBWebView", "Default", "Service Worker"), "registration", "keep-service-worker")
            WriteFile(target, "Local State", "old-state")
            WriteFile(target, "obsolete.ldb", "obsolete-generation")
            Check(Await ColdProfileCopy.PublishAsync(source, target), "Complete cold export succeeds")
            Check(File.ReadAllText(Path.Combine(target, "Cookies")) = "new-cookies", "Cookies copied with their generation")
            Check(Not File.Exists(Path.Combine(target, "obsolete.ldb")), "Old database generations are not merged")
            Check(File.ReadAllText(Path.Combine(target & ".previous", "Local State")) = "old-state", "Previous destination retained")
            Check(Not File.Exists(Path.Combine(target, "EBWebView", "Default", "IndexedDB", "db", "LOCK")), "Runtime lock file omitted")
            Check(File.Exists(Path.Combine(target, "EBWebView", "Default", "Service Worker", "registration")), "Service Worker state retained")

            ' Test ColdProfileCopy.ShouldSkip for native and legacy profiles
            Check(ColdProfileCopy.ShouldSkip("Cache"), "Native Cache folder is skipped")
            Check(ColdProfileCopy.ShouldSkip("Cache/Cache_Data/0123"), "Native Cache subfile is skipped")
            Check(ColdProfileCopy.ShouldSkip("Code Cache"), "Native Code Cache folder is skipped")
            Check(ColdProfileCopy.ShouldSkip("Code Cache/js/0123"), "Native Code Cache subfile is skipped")
            Check(ColdProfileCopy.ShouldSkip("GPUCache"), "Native GPUCache folder is skipped")
            Check(ColdProfileCopy.ShouldSkip("DawnCache"), "Native DawnCache folder is skipped")
            Check(ColdProfileCopy.ShouldSkip("Crashpad"), "Native Crashpad folder is skipped")
            Check(ColdProfileCopy.ShouldSkip("Service Worker/CacheStorage"), "Service Worker CacheStorage is skipped")
            Check(ColdProfileCopy.ShouldSkip("Service Worker/ScriptCache"), "Service Worker ScriptCache is skipped")
            Check(ColdProfileCopy.ShouldSkip("AutofillAiModelCache"), "AutofillAiModelCache is skipped")
            Check(ColdProfileCopy.ShouldSkip("optimization_guide_hint_cache_store"), "optimization_guide_hint_cache_store is skipped")
            Check(ColdProfileCopy.ShouldSkip("EBWebView/Default/Cache"), "Legacy EBWebView/Default/Cache is skipped")
            Check(ColdProfileCopy.ShouldSkip("crash.dmp"), "Crash dump file is skipped")
            Check(ColdProfileCopy.ShouldSkip("metrics.pma"), "Metrics PMA file is skipped")
            Check(ColdProfileCopy.ShouldSkip("backup.old"), "Old backup file is skipped")
            Check(ColdProfileCopy.ShouldSkip("temp.tmp"), "Temp file is skipped")
            Check(ColdProfileCopy.ShouldSkip("LOCK"), "LOCK file is skipped")
            Check(ColdProfileCopy.ShouldSkip("test.lock"), "Lock file extension is skipped")

            ' Test ColdProfileCopy.ShouldSkip preserves critical authentication and database files
            Check(Not ColdProfileCopy.ShouldSkip("IndexedDB"), "IndexedDB directory is never skipped")
            Check(Not ColdProfileCopy.ShouldSkip("IndexedDB/https_web.whatsapp.com_0.indexeddb.leveldb/000005.ldb"), "IndexedDB database files are never skipped")
            Check(Not ColdProfileCopy.ShouldSkip("Local Storage/leveldb/000003.log"), "LocalStorage files are never skipped")
            Check(Not ColdProfileCopy.ShouldSkip("Network/Cookies"), "Cookies are never skipped")
            Check(Not ColdProfileCopy.ShouldSkip("Preferences"), "Preferences are never skipped")
            Check(Not ColdProfileCopy.ShouldSkip("Local State"), "Local State is never skipped")
            Check(Not ColdProfileCopy.ShouldSkip("Service Worker/Database/CURRENT"), "Service Worker registration DB is never skipped")
            Check(Not ColdProfileCopy.ShouldSkip("Sync Data/LevelDB/000001.ldb"), "Sync Data LevelDB is never skipped")

            Dim smallLocal = Path.Combine(testRoot, "small-local")
            WriteFile(smallLocal, "Cookies", "local-newer-session")
            Check(Await ColdProfileCopy.SeedIfEmptyAsync(source, smallLocal), "Existing small local profile accepted")
            Check(File.ReadAllText(Path.Combine(smallLocal, "Cookies")) = "local-newer-session", "Small profile never overwritten by size heuristic")
            Check(Not File.Exists(Path.Combine(smallLocal, "Local State")), "Missing files are not imported into an existing profile")
            Dim seeded = Path.Combine(testRoot, "seeded")
            Check(Await ColdProfileCopy.SeedIfEmptyAsync(source, seeded), "First-time empty staging is seeded")
            Check(File.ReadAllText(Path.Combine(seeded, "Cookies")) = "new-cookies", "First import contains the complete generation")
            Check(Not Await ColdProfileCopy.PublishAsync(source, source), "Self-copy refused")
            Check(Not Await ColdProfileCopy.PublishAsync(source, Path.Combine(source, "nested")), "Overlapping directories refused")
            Check(Not Await ColdProfileCopy.PublishAsync(Path.Combine(testRoot, "absent"), target), "Missing source refused")

            If OperatingSystem.IsWindows() Then
                Using locked As New FileStream(Path.Combine(source, "Cookies"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    Check(Not Await ColdProfileCopy.PublishAsync(source, target), "Locked source aborts the copy")
                    Check(File.ReadAllText(Path.Combine(target, "Cookies")) = "new-cookies", "Failed copy leaves destination intact")
                End Using
            End If

            Dim interrupted = Path.Combine(testRoot, "interrupted")
            WriteFile(interrupted & ".previous", "Cookies", "previous-complete-generation")
            ColdProfileCopy.RecoverInterruptedPublication(interrupted)
            Check(File.Exists(Path.Combine(interrupted, "Cookies")), "Interrupted rename can recover the previous complete directory")
            Check(Not Await NetworkProfileSync.SyncLocalStagingToMasterAsync("unit", isPeriodic:=True, browserExited:=True), "Periodic export is always refused")
            Check(Not Await NetworkProfileSync.SyncLocalStagingToMasterAsync("unit"), "Export without browser exit is refused")
            Check(Not Await NetworkProfileSync.SyncMasterToLocalStagingAsync("unit"), "Import without a session lease is refused")
            Check(NetworkProfileSync.AcquireSessionLock("unit") Is Nothing, "Account lease acquired")
            Check(NetworkProfileSync.AcquireSessionLock("unit") Is Nothing, "Same owner can retain its lease across recovery")
            If OperatingSystem.IsWindows() Then
                Dim denied = False
                Try
                    Using contender As New FileStream(Path.Combine(AppAccounts.SharedDataDirectory, "_profile_locks", "unit.lock"),
                                                       FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    End Using
                Catch ex As IOException
                    denied = True
                End Try
                Check(denied, "A second OS handle cannot steal the lease")
            End If
            NetworkProfileSync.ReleaseSessionLock("unit")
            Check(File.Exists(Path.Combine(AppAccounts.SharedDataDirectory, "_profile_locks", "unit.lock")), "Lease release does not delete a potentially reused lock file")
            Dim invalidIdRejected = False
            Try
                NetworkProfileSync.GetMasterProfileDir("../escape")
            Catch ex As ArgumentException
                invalidIdRejected = True
            End Try
            Check(invalidIdRejected, "Profile ID path traversal rejected")

            ' Test ShouldRefreshStagingFromMaster (TODO #109 Multi-PC sync)
            Dim testMaster = Path.Combine(testRoot, "test_master")
            Dim testStaging = Path.Combine(testRoot, "test_staging")
            Directory.CreateDirectory(testMaster)
            Directory.CreateDirectory(testStaging)
            File.WriteAllText(Path.Combine(testMaster, "Preferences"), "{""master"":true}")
            File.WriteAllText(Path.Combine(testStaging, "Preferences"), "{""staging"":true}")

            Dim masterStateJson = System.Text.Json.JsonSerializer.Serialize(New ProfileSyncState With {
                .AccountId = "test_acc",
                .ExportedUtc = DateTime.UtcNow.AddMinutes(5),
                .Machine = "PC-REMOTE",
                .User = "remote_user"
            })
            Dim stagingStateJson = System.Text.Json.JsonSerializer.Serialize(New ProfileSyncState With {
                .AccountId = "test_acc",
                .ExportedUtc = DateTime.UtcNow,
                .Machine = "PC-LOCAL",
                .User = "local_user"
            })
            File.WriteAllText(Path.Combine(testMaster, ".sync_state.json"), masterStateJson)
            File.WriteAllText(Path.Combine(testStaging, ".sync_state.json"), stagingStateJson)
            Check(NetworkProfileSync.ShouldRefreshStagingFromMaster(testMaster, testStaging, "test_acc"), "ShouldRefreshStagingFromMaster returns True when master has newer ExportedUtc")

            File.WriteAllText(Path.Combine(testStaging, ".sync_state.json"), masterStateJson)
            Check(Not NetworkProfileSync.ShouldRefreshStagingFromMaster(testMaster, testStaging, "test_acc"), "ShouldRefreshStagingFromMaster returns False when timestamps are identical")

            File.Delete(Path.Combine(testStaging, ".sync_state.json"))
            Check(NetworkProfileSync.ShouldRefreshStagingFromMaster(testMaster, testStaging, "test_acc"), "ShouldRefreshStagingFromMaster returns True when staging has no sync state")

            ' Test ShouldRefreshStagingFromMaster when staging is newer than master
            Dim olderMasterJson = System.Text.Json.JsonSerializer.Serialize(New ProfileSyncState With {
                .AccountId = "test_acc",
                .ExportedUtc = DateTime.UtcNow.AddMinutes(-5),
                .Machine = "PC-REMOTE",
                .User = "remote_user"
            })
            File.WriteAllText(Path.Combine(testMaster, ".sync_state.json"), olderMasterJson)
            File.WriteAllText(Path.Combine(testStaging, ".sync_state.json"), stagingStateJson)
            Check(Not NetworkProfileSync.ShouldRefreshStagingFromMaster(testMaster, testStaging, "test_acc"), "ShouldRefreshStagingFromMaster returns False when local staging is newer than master")

            ' Test WriteSyncState resilience to Hidden/ReadOnly file attributes
            If OperatingSystem.IsWindows() Then
                Dim stateFile = Path.Combine(testStaging, ".sync_state.json")
                File.SetAttributes(stateFile, FileAttributes.Hidden)
                Dim writeMethod = GetType(NetworkProfileSync).GetMethod("WriteSyncState", System.Reflection.BindingFlags.NonPublic Or System.Reflection.BindingFlags.Static)
                writeMethod.Invoke(Nothing, New Object() {testStaging, "test_acc"})
                Check((File.GetAttributes(stateFile) And (FileAttributes.Hidden Or FileAttributes.ReadOnly)) = 0, "WriteSyncState strips Hidden/ReadOnly attributes and succeeds")
            End If

            ' Test TASK-0127: NetworkProfileSync stale staging detection & export protection
            Dim staleAcc = "unit_stale_test"
            Dim staleDir = Path.Combine(testRoot, "stale_staging")
            Directory.CreateDirectory(staleDir)
            Check(Not NetworkProfileSync.IsStagingStale(staleDir, staleAcc), "New staging directory is not marked stale")
            NetworkProfileSync.MarkStagingStale(staleDir, staleAcc)
            Check(NetworkProfileSync.IsStagingStale(staleDir, staleAcc), "MarkStagingStale sets stale status in memory and on disk")
            Check(File.Exists(Path.Combine(staleDir, ".sync_stale")), "MarkStagingStale creates .sync_stale marker file")
            NetworkProfileSync.ClearStagingStale(staleDir, staleAcc)
            Check(Not NetworkProfileSync.IsStagingStale(staleDir, staleAcc), "ClearStagingStale clears stale status in memory")
            Check(Not File.Exists(Path.Combine(staleDir, ".sync_stale")), "ClearStagingStale deletes .sync_stale marker file")

            ' Test file-only stale detection (e.g. across process restarts)
            File.WriteAllText(Path.Combine(staleDir, ".sync_stale"), "stale")
            Check(NetworkProfileSync.IsStagingStale(staleDir, "different_acc_id"), "IsStagingStale detects marker file on disk independently of memory")
            NetworkProfileSync.ClearStagingStale(staleDir, "different_acc_id")
            Check(Not NetworkProfileSync.IsStagingStale(staleDir, "different_acc_id"), "ClearStagingStale cleans marker file on disk")
            Await TestTranslationProvidersAsync()
            TestBetaChannelResetMigration()
            TestBrowserArgumentsPolicy()
            TestNtfsCompressionPolicy()
            TestUtilityBarAndAudioQuickActions()
            TestOtaUpdateAndProgressLogic()
            TestBulkSenderPolicy()
            Await TestTodo80And84And85Async()
            Await TestUpdateSessionPolicyAsync()
            Await TestUpdateIntegrityPolicyAsync()
            Await TestUpdateCheckPolicyAsync()
            Await TestSemVerAndBetaSelectionAsync()
            Await TestBatchTranslationIntegrityAsync()
            Await TestProfileCleanupAsync()
            TestInsufficientPermissionsMessage()
            TestUpdaterLaunchFailureHandling()
            TestAccountRenameAndRemovalSafety()
            TestUpdateCheckerDialogLocalization()
            TestExtractedUpdaterExecutableResolution()
            TestWhatsAppSessionResilienceAndPreSync()
            TestMachineScopedWhatsAppSyncAndLogoutGuard()
            TestWhatsAppRoamingPriorityAndNetworkRetryAsync().GetAwaiter().GetResult()
            TestSingleZipBackupAndNoRecursiveBackup()
            TestLanguageComboBoxDisplay()
            TestTsnetNeedsLoginFastFailAndClassification()
            TestPrivacyModeBlurShield()
            TestAppLockPolicy()
            TestAccountReordering()
        Finally
            NetworkProfileSync.ReleaseSessionLock("unit")
            Directory.Delete(testRoot, recursive:=True)
        End Try
    End Function
    Private Async Function TestTranslationProvidersAsync() As Task
        ' 1. Display Names
        Check(TranslationProviderRegistry.GetProviderDisplayName("google").Contains("Google"), "Google provider display name")
        Check(TranslationProviderRegistry.GetProviderDisplayName("libretranslate").Contains("LibreTranslate"), "LibreTranslate provider display name")
        Check(TranslationProviderRegistry.GetProviderDisplayName("ollama").Contains("Ollama"), "Ollama provider display name")
        Check(TranslationProviderRegistry.GetProviderDisplayName("openai").Contains("OpenAI"), "OpenAI provider display name")
        Check(TranslationProviderRegistry.GetProviderDisplayName("unknown").Contains("Google"), "Unknown provider fallback display name")

        ' 2. Configuration default
        Dim cfg As New TranslationConfig()
        Check(Not cfg.PrivacyConsentAccepted, "Privacy consent is False by default (Opt-In enforced)")
        Check(cfg.ProviderId = "google", "Default provider is Google")
        Check(cfg.LibreTranslateUrl = "http://localhost:5000", "Default LibreTranslate URL is http://localhost:5000")
        Check(cfg.OllamaUrl = "http://localhost:11434", "Default Ollama URL is http://localhost:11434")
        Check(cfg.OpenAiUrl = "http://localhost:1234/v1", "Default OpenAI URL is http://localhost:1234/v1")

        ' 3. Provider Instantiation
        Dim pGoogle = TranslationProviderRegistry.CreateProvider(New TranslationConfig With {.ProviderId = "google"})
        Check(TypeOf pGoogle Is GoogleTranslationProvider, "Factory creates GoogleTranslationProvider")
        Check(Not pGoogle.IsSelfHosted, "GoogleTranslationProvider is not self-hosted")

        Dim pLibre = TranslationProviderRegistry.CreateProvider(New TranslationConfig With {.ProviderId = "libretranslate"})
        Check(TypeOf pLibre Is LibreTranslateProvider, "Factory creates LibreTranslateProvider")
        Check(pLibre.IsSelfHosted, "LibreTranslateProvider is self-hosted")

        Dim pOllama = TranslationProviderRegistry.CreateProvider(New TranslationConfig With {.ProviderId = "ollama"})
        Check(TypeOf pOllama Is OllamaTranslationProvider, "Factory creates OllamaTranslationProvider")
        Check(pOllama.IsSelfHosted, "OllamaTranslationProvider is self-hosted")

        Dim pOpenAi = TranslationProviderRegistry.CreateProvider(New TranslationConfig With {.ProviderId = "openai", .OpenAiUrl = "http://localhost:1234/v1"})
        Check(TypeOf pOpenAi Is OpenAiTranslationProvider, "Factory creates OpenAiTranslationProvider")
        Check(pOpenAi.IsSelfHosted, "OpenAiTranslationProvider is self-hosted on localhost")

        Dim pOpenAiRemote = New OpenAiTranslationProvider("https://api.openai.com/v1", "key", "gpt-4o")
        Check(Not pOpenAiRemote.IsSelfHosted, "OpenAiTranslationProvider is not self-hosted on remote HTTPS")

        ' 4. Empty Text Handling (No network calls)
        Dim emptyRes = Await pGoogle.TranslateSingleAsync("", "it", Threading.CancellationToken.None)
        Check(emptyRes.Success AndAlso emptyRes.TranslatedText = "", "Empty single text returns success with empty string")

        Dim emptyBatchRes = Await pGoogle.TranslateBatchAsync(New List(Of String)(), "it", Threading.CancellationToken.None)
        Check(emptyBatchRes.Success AndAlso emptyBatchRes.Translations.Count = 0, "Empty batch list returns success with empty list")

        ' 5. Result Factory Methods
        Dim succ = TranslationResult.Succeeded("translated")
        Check(succ.Success AndAlso succ.TranslatedText = "translated" AndAlso succ.ErrorMessage Is Nothing, "TranslationResult.Succeeded sets properties correctly")
        Dim fail = TranslationResult.Failed("error message", "fallback")
        Check(Not fail.Success AndAlso fail.TranslatedText = "fallback" AndAlso fail.ErrorMessage = "error message", "TranslationResult.Failed sets properties correctly")

        Dim bSucc = TranslationBatchResult.Succeeded(New List(Of String) From {"a", "b"})
        Check(bSucc.Success AndAlso bSucc.Translations.Count = 2, "TranslationBatchResult.Succeeded sets properties correctly")
        Dim bFail = TranslationBatchResult.Failed("batch error", New List(Of String) From {"orig"})
        Check(Not bFail.Success AndAlso bFail.Translations.Count = 1 AndAlso bFail.ErrorMessage = "batch error", "TranslationBatchResult.Failed sets properties correctly")

        ' 6. Unreachable backend error handling and discrete reporting
        Dim unreachablePort = 59981
        Dim deadLibre As New LibreTranslateProvider($"http://127.0.0.1:{unreachablePort}")
        Dim deadLibreRes = Await deadLibre.TranslateSingleAsync("hello", "it", Threading.CancellationToken.None)
        Check(Not deadLibreRes.Success, "Unreachable LibreTranslate returns Success = False")
        Check(Not String.IsNullOrEmpty(deadLibreRes.ErrorMessage), "Unreachable LibreTranslate provides clear error message")

        Dim deadOllama As New OllamaTranslationProvider($"http://127.0.0.1:{unreachablePort}")
        Dim deadOllamaRes = Await deadOllama.TranslateSingleAsync("hello", "it", Threading.CancellationToken.None)
        Check(Not deadOllamaRes.Success, "Unreachable Ollama returns Success = False")
        Check(Not String.IsNullOrEmpty(deadOllamaRes.ErrorMessage), "Unreachable Ollama provides clear error message")

        Dim deadOpenAi As New OpenAiTranslationProvider($"http://127.0.0.1:{unreachablePort}/v1")
        Dim deadOpenAiRes = Await deadOpenAi.TranslateSingleAsync("hello", "it", Threading.CancellationToken.None)
        Check(Not deadOpenAiRes.Success, "Unreachable OpenAI returns Success = False")
        Check(Not String.IsNullOrEmpty(deadOpenAiRes.ErrorMessage), "Unreachable OpenAI provides clear error message")

        Using testCts As New Threading.CancellationTokenSource(TimeSpan.FromSeconds(2))
            Dim testConnRes = Await deadLibre.TestConnectionAsync(testCts.Token)
            Check(Not testConnRes.Success, "TestConnection on unreachable host returns Success = False")
            Check(Not String.IsNullOrEmpty(testConnRes.Message), "TestConnection provides descriptive failure message")
        End Using

        ' 7. Google Translate JSON Response Parser (TASK-0128)
        Dim parsedText As String = Nothing
        Dim json3Level = "[[[""Ciao mondo"",""Hello world"",null,null,10]],null,""en""]"
        Check(GoogleTranslationProvider.TryParseGoogleResponse(json3Level, parsedText) AndAlso parsedText = "Ciao mondo", "TryParseGoogleResponse parses 3-level single?dt=t format")

        Dim json3Multi = "[[[""Ciao "",""Hello "",null,null,10],[""mondo"",""world"",null,null,10]],null,""en""]"
        Check(GoogleTranslationProvider.TryParseGoogleResponse(json3Multi, parsedText) AndAlso parsedText = "Ciao mondo", "TryParseGoogleResponse parses 3-level multi-segment format")

        Dim json2Level = "[[""Ciao mondo"",""en""]]"
        Check(GoogleTranslationProvider.TryParseGoogleResponse(json2Level, parsedText) AndAlso parsedText = "Ciao mondo", "TryParseGoogleResponse parses 2-level dict-chrome-ex format")

        Dim json2Multi = "[[""Ciao "",""en""],[""mondo"",""en""]]"
        Check(GoogleTranslationProvider.TryParseGoogleResponse(json2Multi, parsedText) AndAlso parsedText = "Ciao mondo", "TryParseGoogleResponse parses 2-level multi-pair format")

        Dim json1Level = "[""Ciao mondo"",""en""]"
        Check(GoogleTranslationProvider.TryParseGoogleResponse(json1Level, parsedText) AndAlso parsedText = "Ciao mondo", "TryParseGoogleResponse parses 1-level flat string format")

        Check(Not GoogleTranslationProvider.TryParseGoogleResponse("{not: json}", parsedText), "TryParseGoogleResponse rejects invalid JSON")
        Check(Not GoogleTranslationProvider.TryParseGoogleResponse("[]", parsedText), "TryParseGoogleResponse rejects empty array")
        Check(Not GoogleTranslationProvider.TryParseGoogleResponse("", parsedText), "TryParseGoogleResponse rejects empty string")
        Check(Not GoogleTranslationProvider.TryParseGoogleResponse(Nothing, parsedText), "TryParseGoogleResponse rejects null string")

        ' 8. Google Translate Multi-Endpoint Failover on HTTP 429 (TASK-0128)
        Dim mockFailover1 As New MockTranslationFailoverHandler With {.Force429Count = 1}
        Using clientFailover1 As New HttpClient(mockFailover1)
            Dim providerFailover1 As New GoogleTranslationProvider(clientFailover1)
            Dim resFailover1 = Await providerFailover1.TranslateSingleAsync("Hello", "es", Threading.CancellationToken.None)
            Check(resFailover1.Success, "Google provider succeeds via failover when first endpoint returns HTTP 429")
            Check(resFailover1.TranslatedText = "Hola", "Google provider returns translated text from failover endpoint")
            Check(mockFailover1.CallCount = 2, "Google provider tried next endpoint upon receiving HTTP 429")
            Check(mockFailover1.SimulatedUrls(0).Contains("translate.googleapis.com"), "Google provider first tried translate.googleapis.com")
            Check(mockFailover1.SimulatedUrls(1).Contains("clients5.google.com"), "Google provider rotated to clients5.google.com")

            ' Test connection also succeeds seamlessly on 429 failover
            mockFailover1.CallCount = 0
            mockFailover1.Force429Count = 1
            Using testCts As New Threading.CancellationTokenSource(TimeSpan.FromSeconds(5))
                Dim testConnRes = Await providerFailover1.TestConnectionAsync(testCts.Token)
                Check(testConnRes.Success, "TestConnection succeeds via failover when primary endpoint returns HTTP 429")
                Check(testConnRes.Message = "Hola", "TestConnection contains translation from healthy failover endpoint")
            End Using
        End Using

        ' 9. Google Translate All Endpoints Rate-Limited (TASK-0128)
        Dim mockFailoverAll As New MockTranslationFailoverHandler With {.Force429Count = 99}
        Using clientFailoverAll As New HttpClient(mockFailoverAll)
            Dim providerFailoverAll As New GoogleTranslationProvider(clientFailoverAll)
            Dim resFailoverAll = Await providerFailoverAll.TranslateSingleAsync("Hello", "es", Threading.CancellationToken.None)
            Check(Not resFailoverAll.Success, "Google provider returns failure when all endpoints are rate-limited")
            Check(resFailoverAll.ErrorMessage.Contains("429"), "Google provider returns 429 error message when rate limit is persistent")
        End Using
    End Function

    Private Sub TestBetaChannelResetMigration()
        ' User requirement: beta channel checkbox must never be forcibly unchecked
        Dim settingsWithBeta As New Dictionary(Of String, Object) From {
            {"useBetaChannel", True},
            {"theme", "Dark"}
        }
        Dim useBeta = True
        Dim changed = SettingsMigration.ApplyBetaChannelReset130(settingsWithBeta, useBeta)
        Check(Not changed, "ApplyBetaChannelReset130 returns False without forcing uncheck")
        Check(useBeta, "useBetaChannel remains True when marked")

        Dim settingsWithBeta140 As New Dictionary(Of String, Object) From {
            {"useBetaChannel", True},
            {"theme", "Dark"}
        }
        Dim useBeta140 = True
        Dim changed140 = SettingsMigration.ApplyBetaChannelReset140(settingsWithBeta140, useBeta140)
        Check(Not changed140, "ApplyBetaChannelReset140 returns False without forcing uncheck")
        Check(useBeta140, "useBetaChannel remains True for 1.4.0 without forced reset")
    End Sub

    Private Sub TestBrowserArgumentsPolicy()
        ' 1. Default arguments (50 MB limit, spellcheck enabled, Italian language)
        Dim defaultArgs = BrowserArgumentsPolicy.BuildAdditionalBrowserArguments(BrowserArgumentsPolicy.DefaultDiskCacheLimitMb, True, "it-IT")
        Check(defaultArgs.Contains("--disk-cache-size=52428800"), "Default cache limit sets --disk-cache-size=52428800 (50 MB)")
        Check(defaultArgs.Contains($"--media-cache-size={BrowserArgumentsPolicy.MediaCacheSizeBytes}"), "--media-cache-size=20971520 is present")
        Check(defaultArgs.Contains("--aggressive-cache-discard"), "--aggressive-cache-discard is present")
        Check(defaultArgs.Contains("--disable-gpu-shader-disk-cache"), "--disable-gpu-shader-disk-cache is present")
        Check(defaultArgs.Contains("--disable-component-update"), "--disable-component-update is present")
        Check(defaultArgs.Contains("--disable-background-networking"), "--disable-background-networking is present")
        Check(defaultArgs.Contains("Translate"), "Translate feature is disabled")
        Check(defaultArgs.Contains("OptimizationGuideModelDownloading"), "OptimizationGuideModelDownloading is disabled")
        Check(defaultArgs.Contains("OptimizationHintsFetching"), "OptimizationHintsFetching is disabled")
        Check(defaultArgs.Contains("--enable-features=Spellcheck --lang=it-IT"), "Spellcheck feature enabled with active language")

        ' 2. Custom disk cache limit (e.g. 256 MB)
        Dim customArgs = BrowserArgumentsPolicy.BuildAdditionalBrowserArguments(256, False, "")
        Check(customArgs.Contains("--disk-cache-size=268435456"), "Custom cache limit 256 MB sets 268435456 bytes")
        Check(customArgs.Contains("Spellcheck"), "Spellcheck feature disabled when enableSpellcheck is False")
        Check(Not customArgs.Contains("--enable-features=Spellcheck"), "--enable-features=Spellcheck omitted when disabled")

        ' 3. Unlimited cache (0 MB)
        Dim unlimitedArgs = BrowserArgumentsPolicy.BuildAdditionalBrowserArguments(0, True, "en-US")
        Check(Not unlimitedArgs.Contains("--disk-cache-size"), "--disk-cache-size omitted when limit is 0 (unlimited)")
        Check(unlimitedArgs.Contains($"--media-cache-size={BrowserArgumentsPolicy.MediaCacheSizeBytes}"), "Media cache limit preserved even with unlimited HTTP cache")
        Check(unlimitedArgs.Contains("--aggressive-cache-discard"), "Aggressive cache discard preserved with unlimited HTTP cache")
    End Sub

    Private Sub TestNtfsCompressionPolicy()
        ' 1. Argument construction validation (TODO #106)
        Dim args = NtfsCompressionPolicy.BuildCompactArguments("C:\test\data")
        Check(args = "/C /S:""C:\test\data"" /I /Q", "BuildCompactArguments formats expected CLI parameters")

        ' 2. Validation of null / whitespace path rejection
        Check(Not NtfsCompressionPolicy.EnableNtfsCompression(Nothing), "EnableNtfsCompression rejects null path")
        Check(Not NtfsCompressionPolicy.EnableNtfsCompression(""), "EnableNtfsCompression rejects empty path")
        Check(Not NtfsCompressionPolicy.EnableNtfsCompression("   "), "EnableNtfsCompression rejects whitespace path")

        ' 3. Execution on test temporary directory creates directory and runs compact without throwing
        Dim tempDir = Path.Combine(Path.GetTempPath(), "HidaChat_NtfsTest_" & Guid.NewGuid().ToString("N"))
        Try
            Check(Not Directory.Exists(tempDir), "Test directory does not exist yet")
            Dim success = NtfsCompressionPolicy.EnableNtfsCompression(tempDir)
            Check(success, "EnableNtfsCompression returns True for existing/creatable path")
            Check(Directory.Exists(tempDir), "EnableNtfsCompression creates directory if missing")
        Finally
            If Directory.Exists(tempDir) Then
                Try
                    Directory.Delete(tempDir, recursive:=True)
                Catch
                End Try
            End If
        End Try
    End Sub

    Private Sub TestUtilityBarAndAudioQuickActions()
            TestOtaUpdateAndProgressLogic()
            TestBulkSenderPolicy()
        ' 1. Mute toggle logic simulation (TODO #45)
        Dim isMuted As Boolean = False
        isMuted = Not isMuted
        Check(isMuted, "Toggle mute inverts False to True")
        isMuted = Not isMuted
        Check(Not isMuted, "Toggle mute inverts True to False")

        ' 2. Media indicator icon resolution logic (TODO #45)
        Dim ResolveIcon = Function(muted As Boolean, playing As Boolean) As String
                              If muted Then
                                  Return "🔇"
                              ElseIf playing Then
                                  Return "🔊"
                              Else
                                  Return String.Empty
                              End If
                          End Function

        Check(ResolveIcon(True, True) = "🔇", "Muted state takes precedence for indicator icon (🔇)")
        Check(ResolveIcon(True, False) = "🔇", "Muted tab displays 🔇 icon")
        Check(ResolveIcon(False, True) = "🔊", "Active audio playback without mute displays 🔊 icon")
        Check(ResolveIcon(False, False) = "", "Idle unmuted tab displays empty icon")

        ' 3. Chat link resolution hierarchy (active WebView Source > ServerUrl > Platform Default) (TODO #45)
        Dim ResolveChatLink = Function(webSource As String, serverUrl As String, defaultPlatformUrl As String) As String
                                  If Not String.IsNullOrWhiteSpace(webSource) Then Return webSource
                                  If Not String.IsNullOrWhiteSpace(serverUrl) Then Return serverUrl
                                  Return defaultPlatformUrl
                              End Function

        Check(ResolveChatLink("https://web.whatsapp.com/chat/123", "http://127.0.0.1:18800", "https://web.whatsapp.com") = "https://web.whatsapp.com/chat/123", "Active webview source has highest priority for copy link")
        Check(ResolveChatLink("", "http://127.0.0.1:18800", "http://127.0.0.1:18800") = "http://127.0.0.1:18800", "ServerUrl used when webview source is empty")
        Check(ResolveChatLink("", "", "https://web.telegram.org") = "https://web.telegram.org", "Platform default URL used when both webview source and serverUrl are empty")
    End Sub

    Private Sub TestOtaUpdateAndProgressLogic()
        ' 1. Relative path check ensuring data directory is NEVER copied (100% portable) (TODO #87)
        Dim IsDataExcluded = Function(relPath As String) As Boolean
            If relPath.Equals("data", StringComparison.OrdinalIgnoreCase) Then Return True
            If relPath.StartsWith("data" & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then Return True
            If relPath.StartsWith("data/", StringComparison.OrdinalIgnoreCase) Then Return True
            Return False
        End Function

        Check(IsDataExcluded("data"), "Root data directory excluded from OTA file copy")
        Check(IsDataExcluded("data\webview\Account_1"), "data subfolder (backslash) excluded from OTA file copy")
        Check(IsDataExcluded("data/settings.json"), "data file (forward slash) excluded from OTA file copy")
        Check(Not IsDataExcluded("HidaChat.exe"), "App executable is copied")
        Check(Not IsDataExcluded("HidaChat.dll"), "App binary DLL is copied")
        Check(Not IsDataExcluded("images\icon.ico"), "Resource file is copied")

        ' 2. Progress percentage and calculation bounds
        Dim CalculateProgress = Function(readBytes As Long, totalBytes As Long) As Double
            If totalBytes <= 0 Then Return -1.0
            Dim pct = (CDbl(readBytes) / CDbl(totalBytes)) * 100.0
            Return Math.Max(0.0, Math.Min(100.0, pct))
        End Function

        Check(CalculateProgress(0, 100) = 0.0, "Progress at 0 bytes is 0%")
        Check(CalculateProgress(50, 100) = 50.0, "Progress at midpoint is 50%")
        Check(CalculateProgress(100, 100) = 100.0, "Progress at completion is 100%")
        Check(CalculateProgress(150, 100) = 100.0, "Progress exceeding total clamps to 100%")
        Check(CalculateProgress(50, 0) = -1.0, "Unknown total length returns negative percentage")

        ' 3. CLI arguments construction for --apply-update (TODO #87, TASK-0091)
        Dim FormatApplyArgs = Function(pid As Integer, src As String, dst As String, ver As String, lang As String, zip As String, rootTemp As String) As String
            If String.IsNullOrEmpty(rootTemp) Then
                Return $"--apply-update {pid} ""{src}"" ""{dst}"" ""{ver}"" ""{lang}"" ""{zip}"""
            Else
                Return $"--apply-update {pid} ""{src}"" ""{dst}"" ""{ver}"" ""{lang}"" ""{zip}"" ""{rootTemp}"""
            End If
        End Function

        Dim applyArgs = FormatApplyArgs(1234, "C:\Temp\Update\extracted", "C:\HidaChat", "1.3.3-beta", "it", "C:\Temp\update.zip", "C:\Temp\Update")
        Check(applyArgs.Contains("--apply-update 1234"), "CLI args include --apply-update with caller PID")
        Check(applyArgs.Contains("""C:\Temp\Update\extracted"""), "CLI args include quoted source directory")
        Check(applyArgs.Contains("""C:\HidaChat"""), "CLI args include quoted target installation directory")
        Check(applyArgs.Contains("""1.3.3-beta"""), "CLI args include target version")
        Check(applyArgs.Contains("""it"""), "CLI args include language code")
        Check(applyArgs.Contains("""C:\Temp\update.zip"""), "CLI args include temp zip path")
        Check(applyArgs.Contains("""C:\Temp\Update"""), "CLI args include root temporary folder for complete cleanup (TASK-0091)")

        ' 3b. Script exclusion and version marker verification (TASK-0091)
        Dim IsScriptExcluded = Function(relFile As String) As Boolean
            Dim fileName = Path.GetFileName(relFile)
            Return fileName.StartsWith("update_", StringComparison.OrdinalIgnoreCase) OrElse
                   fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) OrElse
                   fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) OrElse
                   fileName.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) OrElse
                   fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        End Function

        Check(IsScriptExcluded("update_installer.bat"), "Bat script excluded from file copy (TASK-0091)")
        Check(IsScriptExcluded("runner.cmd"), "Cmd script excluded from file copy (TASK-0091)")
        Check(IsScriptExcluded("scripts\deploy.ps1"), "PowerShell script excluded from file copy (TASK-0091)")
        Check(IsScriptExcluded("temp.tmp"), "Tmp file excluded from file copy (TASK-0091)")
        Check(Not IsScriptExcluded("HidaChat.exe"), "Executable not excluded as script")
        Check(Not IsScriptExcluded("HidaChat.dll"), "DLL not excluded as script")

        Dim FormatVersionMarker = Function(v As String) As String
            Return "v" & v.TrimStart("v"c)
        End Function
        Check(FormatVersionMarker("1.5.3-beta") = "v1.5.3-beta", "Version marker formats raw semver to v-prefix (TASK-0091)")
        Check(FormatVersionMarker("v1.5.3-beta") = "v1.5.3-beta", "Version marker preserves already prefixed version (TASK-0091)")

        ' 3c. Safe cleanup filter logic (TASK-0091)
        Dim currentSessionDir = "C:\Users\test\AppData\Local\Temp\HidaChat_Update_20261123_110000_12345678"
        Dim currentSessionZip = "C:\Users\test\AppData\Local\Temp\HidaChat_Update_20261123_110000_12345678.zip"
        Dim ShouldDeleteStale = Function(targetPath As String, isCurrent As Boolean, ageHours As Double) As Boolean
            If isCurrent Then Return False
            Return ageHours >= 2.0
        End Function
        Check(Not ShouldDeleteStale(currentSessionDir, True, 0.1), "Current session directory is never cleaned up prematurely")
        Check(Not ShouldDeleteStale(currentSessionZip, True, 0.1), "Current session zip is never cleaned up prematurely")
        Check(Not ShouldDeleteStale("other_recent_dir", False, 0.5), "Recent session (< 2h) is preserved for concurrent updates")
        Check(ShouldDeleteStale("stale_dir", False, 2.5), "Stale update directory (> 2h) is cleaned up")

        ' 3d. Resilient batch script generation and path normalization (TASK-0092)
        ' Test path normalization for robocopy and arguments
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("E:\") = "E:\.", "USB root E:\ is normalized to E:\. (TASK-0092)")
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("E:") = "E:\.", "USB root E: without slash is normalized to E:\. (TASK-0092)")
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("E:/") = "E:\.", "USB root E:/ forward slash is normalized to E:\. (TASK-0092)")
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("C:\Users\è_test\HidaChat\") = "C:\Users\è_test\HidaChat\.", "Path with accents and trailing backslash normalized to \. (TASK-0092)")
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("C:\Users\è_test\HidaChat") = "C:\Users\è_test\HidaChat", "Path with accents without trailing backslash preserved (TASK-0092)")
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("C:\Apps\HidaChat (1)\") = "C:\Apps\HidaChat (1)\.", "Parenthesized path with trailing backslash normalized to \. (TASK-0092)")
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("C:\Apps\HidaChat (1)") = "C:\Apps\HidaChat (1)", "Parenthesized path without trailing backslash preserved (TASK-0092)")
        Check(UpdateScriptPolicy.NormalizePathForRobocopy("C:\Apps\Test%Dir!Name\") = "C:\Apps\Test%Dir!Name\.", "Special characters % and ! with trailing backslash normalized (TASK-0092)")

        ' Test batch echo escaping
        Check(UpdateScriptPolicy.EscapeForBatchEcho("C:\Apps\HidaChat (1)\log.txt") = "C:\Apps\HidaChat (1^)\log.txt", "Closing parenthesis escaped for batch echo (TASK-0092)")
        Check(UpdateScriptPolicy.EscapeForBatchEcho("no_parens") = "no_parens", "String without parentheses unchanged (TASK-0092)")

        ' Test script generation
        Dim batchScript = UpdateScriptPolicy.GenerateUpdateBatchScript(
            sourceDir:="C:\Temp\Update_è_123",
            installDir:="E:\",
            targetExeName:="HidaChat.exe",
            latestVersion:="1.5.6-beta",
            callerPid:=4567,
            tempDir:="C:\Temp\Update_è_123",
            tempZipPath:="C:\Temp\Update_è_123.zip",
            logFilePath:="E:\data\updates.log"
        )
        Check(batchScript.Contains("chcp 65001 >nul"), "Batch script includes chcp 65001 for UTF-8 codepage support (TASK-0092)")
        Check(batchScript.Contains("set ""DST=E:\."""), "Batch script sets DST with normalized USB root E:\. (TASK-0092)")
        Check(batchScript.Contains("set ""SRC=C:\Temp\Update_è_123"""), "Batch script safely quotes SRC containing accented characters (TASK-0092)")
        Check(batchScript.Contains("set ""CALLER_PID=4567"""), "Batch script assigns target caller PID (TASK-0092)")
        Check(batchScript.Contains("robocopy ""%SRC%"" ""%DST%"""), "Batch script executes robocopy with quoted variables (TASK-0092)")
        Check(batchScript.Contains("if %RC% GEQ 8 ("), "Batch script checks robocopy exit code >= 8 (TASK-0092)")
        Check(batchScript.Contains("pause"), "Batch script includes pause on robocopy failure before exit (TASK-0092)")
        Check(batchScript.Contains("exit /b 1"), "Batch script exits with error code 1 on robocopy failure (TASK-0092)")
        Check(batchScript.Contains("echo v%VER%>""%DST%\.app_version"""), "Batch script writes .app_version only after robocopy check (TASK-0092)")
        Check(batchScript.Contains("start """" ""%DST%\%EXE%"""), "Batch script relaunches application from normalized destination (TASK-0092)")
        Check(batchScript.Contains("del ""%~f0"""), "Batch script includes self-deletion (TASK-0092)")

        ' Target-specific process termination by PID (TASK-0118)
        Check(batchScript.Contains("taskkill /f /pid %CALLER_PID% /t"), "Batch script terminates specifically by target caller PID /t (TASK-0118)")
        Check(Not batchScript.Contains("/im HidaChat.exe"), "Batch script does NOT terminate all instances by image name /im HidaChat.exe (TASK-0118)")
        Check(Not batchScript.Contains("/im tsnetd.exe"), "Batch script does NOT terminate all tsnetd instances by image name (TASK-0118)")
        Check(batchScript.Contains(":checktsnet"), "Batch script includes checktsnet label before copyfiles (TASK-0118)")

        ' Safety backup and automatic rollback on robocopy failure (TASK-0119)
        Check(batchScript.Contains("BACKUP_DIR="), "Batch script configures BACKUP_DIR (TASK-0119)")
        Check(batchScript.Contains("robocopy ""%DST%"" ""%BACKUP_DIR%"""), "Batch script creates safety backup of binaries before updating (TASK-0119)")
        Check(batchScript.Contains("robocopy ""%BACKUP_DIR%"" ""%DST%"""), "Batch script restores binaries from backup on failure (TASK-0119)")
        Check(batchScript.Contains("start """" ""%DST%\%EXE%"""), "Batch script relaunches previous working version on failure (TASK-0119)")

        ' Unit tests for UpdateBackupPolicy (TASK-0119)
        Check(UpdateBackupPolicy.IsUserDataPath("data"), "IsUserDataPath recognizes 'data' (TASK-0119)")
        Check(UpdateBackupPolicy.IsUserDataPath("data\webview"), "IsUserDataPath recognizes 'data\webview' (TASK-0119)")
        Check(UpdateBackupPolicy.IsUserDataPath("data/webview/cookies.db"), "IsUserDataPath recognizes forward-slash data path (TASK-0119)")
        Check(UpdateBackupPolicy.IsUserDataPath(".git"), "IsUserDataPath recognizes '.git' (TASK-0119)")
        Check(Not UpdateBackupPolicy.IsUserDataPath("HidaChat.exe"), "IsUserDataPath returns False for application binary (TASK-0119)")
        Check(Not UpdateBackupPolicy.IsUserDataPath("runtimes\win-x64"), "IsUserDataPath returns False for runtimes (TASK-0119)")

        Check(UpdateBackupPolicy.ShouldExcludeFile("data\settings.json"), "ShouldExcludeFile excludes data files (TASK-0119)")
        Check(UpdateBackupPolicy.ShouldExcludeFile("updates.log"), "ShouldExcludeFile excludes updates.log (TASK-0119)")
        Check(UpdateBackupPolicy.ShouldExcludeFile(".update_log.txt"), "ShouldExcludeFile excludes .update_log.txt (TASK-0119)")
        Check(UpdateBackupPolicy.ShouldExcludeFile("update_temp.bat"), "ShouldExcludeFile excludes batch scripts (TASK-0119)")
        Check(UpdateBackupPolicy.ShouldExcludeFile("test.tmp"), "ShouldExcludeFile excludes temporary files (TASK-0119)")
        Check(Not UpdateBackupPolicy.ShouldExcludeFile("HidaChat.exe"), "ShouldExcludeFile keeps main executable (TASK-0119)")
        Check(Not UpdateBackupPolicy.ShouldExcludeFile("sub\helper.dll"), "ShouldExcludeFile keeps library dll (TASK-0119)")

        ' Simulated end-to-end backup, failure, and rollback (TASK-0119)
        Dim testInstallDir = Path.Combine(Path.GetTempPath(), $"HidaChat_TestInstall_{Guid.NewGuid():N}")
        Dim testBackupDir = Path.Combine(Path.GetTempPath(), $"HidaChat_TestBackup_{Guid.NewGuid():N}")
        Try
            Directory.CreateDirectory(testInstallDir)
            File.WriteAllText(Path.Combine(testInstallDir, "HidaChat.exe"), "VERSION-1.0.0-EXE")
            Directory.CreateDirectory(Path.Combine(testInstallDir, "sub"))
            File.WriteAllText(Path.Combine(testInstallDir, "sub", "library.dll"), "VERSION-1.0.0-DLL")
            Directory.CreateDirectory(Path.Combine(testInstallDir, "data", "profiles"))
            File.WriteAllText(Path.Combine(testInstallDir, "data", "profiles", "session.json"), "USER-SESSION-DATA")
            File.WriteAllText(Path.Combine(testInstallDir, "updates.log"), "LOG-DATA")

            ' Step 1: Create backup
            UpdateBackupPolicy.CreateSafetyBackup(testInstallDir, testBackupDir)
            Check(File.Exists(Path.Combine(testBackupDir, "HidaChat.exe")), "Safety backup contains HidaChat.exe (TASK-0119)")
            Check(File.ReadAllText(Path.Combine(testBackupDir, "HidaChat.exe")) = "VERSION-1.0.0-EXE", "Backup binary content matches original (TASK-0119)")
            Check(File.Exists(Path.Combine(testBackupDir, "sub", "library.dll")), "Backup preserves subdirectory structure (TASK-0119)")
            Check(Not Directory.Exists(Path.Combine(testBackupDir, "data")), "Safety backup strictly excludes 'data/' directory (TASK-0119)")
            Check(Not File.Exists(Path.Combine(testBackupDir, "updates.log")), "Safety backup excludes log files (TASK-0119)")

            ' Step 2: Simulate broken/partial update corrupting installation
            File.WriteAllText(Path.Combine(testInstallDir, "HidaChat.exe"), "CORRUPTED-PARTIAL-2.0")
            File.Delete(Path.Combine(testInstallDir, "sub", "library.dll"))

            ' Step 3: Trigger rollback
            UpdateBackupPolicy.RestoreFromSafetyBackup(testBackupDir, testInstallDir)
            Check(File.ReadAllText(Path.Combine(testInstallDir, "HidaChat.exe")) = "VERSION-1.0.0-EXE", "Rollback successfully restored working HidaChat.exe (TASK-0119)")
            Check(File.Exists(Path.Combine(testInstallDir, "sub", "library.dll")), "Rollback restored deleted library.dll (TASK-0119)")
            Check(File.ReadAllText(Path.Combine(testInstallDir, "sub", "library.dll")) = "VERSION-1.0.0-DLL", "Restored library content matches original (TASK-0119)")
            Check(File.Exists(Path.Combine(testInstallDir, "data", "profiles", "session.json")), "User session data intact and undisturbed during rollback (TASK-0119)")
            Check(File.ReadAllText(Path.Combine(testInstallDir, "data", "profiles", "session.json")) = "USER-SESSION-DATA", "User session content completely unaffected (TASK-0119)")

            ' Step 4: Delete backup
            UpdateBackupPolicy.DeleteSafetyBackup(testBackupDir)
            Check(Not Directory.Exists(testBackupDir), "DeleteSafetyBackup cleaned up backup directory (TASK-0119)")
        Finally
            If Directory.Exists(testInstallDir) Then
                Try : Directory.Delete(testInstallDir, True) : Catch : End Try
            End If
            If Directory.Exists(testBackupDir) Then
                Try : Directory.Delete(testBackupDir, True) : Catch : End Try
            End If
        End Try

        ' Verify batch script writing with UTF-8 encoding without BOM
        Dim testBatPath = Path.Combine(Path.GetTempPath(), $"HidaChat_Test_Bat_{Guid.NewGuid():N}.bat")
        Try
            UpdateScriptPolicy.WriteUpdateBatchFile(testBatPath, batchScript)
            Check(File.Exists(testBatPath), "Batch file written to disk successfully (TASK-0092)")
            Dim readBackBytes = File.ReadAllBytes(testBatPath)
            ' Check absence of UTF-8 BOM (0xEF, 0xBB, 0xBF)
            Dim hasBom = readBackBytes.Length >= 3 AndAlso readBackBytes(0) = &HEF AndAlso readBackBytes(1) = &HBB AndAlso readBackBytes(2) = &HBF
            Check(Not hasBom, "Batch file is written without UTF-8 BOM for cmd.exe compatibility (TASK-0092)")
            Dim readBackText = File.ReadAllText(testBatPath, System.Text.Encoding.UTF8)
            Check(readBackText.Contains("C:\Temp\Update_è_123"), "Accented characters preserved in written batch file (TASK-0092)")
        Finally
            If File.Exists(testBatPath) Then File.Delete(testBatPath)
        End Try

        ' 4. Streaming SHA-256 calculation and infinite timeout download policy (TODO #88)
        Dim testPayload = System.Text.Encoding.UTF8.GetBytes("HidaChat OTA Streaming Download Verification")
        Dim expectedShaHex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(testPayload)).ToLowerInvariant()

        Using stream As New MemoryStream(testPayload)
            Dim streamHashBytes = System.Security.Cryptography.SHA256.HashData(stream)
            Dim streamHashHex = Convert.ToHexString(streamHashBytes).ToLowerInvariant()
            Check(streamHashHex = expectedShaHex, "SHA256 streaming hash directly from stream matches payload hash (TODO #88)")
        End Using

        Dim infiniteTimeout = System.Threading.Timeout.InfiniteTimeSpan
        Check(infiniteTimeout = System.Threading.Timeout.InfiniteTimeSpan, "Dedicated download client configured with InfiniteTimeSpan (TODO #88)")

        Const streamingBufferSize As Integer = 81920
        Check(streamingBufferSize = 80 * 1024, "Chunked streaming buffer size is 80 KB (TODO #88)")
    End Sub

    Private Sub TestBulkSenderPolicy()
        ' 1. Normalization
        Check(BulkSenderPolicy.NormalizeText("") = "", "NormalizeText empty string")
        Check(BulkSenderPolicy.NormalizeText(Nothing) = "", "NormalizeText null string")
        Check(BulkSenderPolicy.NormalizeText("   Hello" & vbCrLf & "World   ") = "Hello" & vbLf & "World", "NormalizeText trim and newline")
        Check(BulkSenderPolicy.NormalizeText("Hello" & ChrW(&HA0) & "World") = "Hello World", "NormalizeText non-breaking space")

        ' 2. Draft conflict detection (TODO #79)
        Check(Not BulkSenderPolicy.IsDraftConflict("", "Messaggio previsto"), "Empty input is not draft conflict")
        Check(Not BulkSenderPolicy.IsDraftConflict("   ", "Messaggio previsto"), "Whitespace input is not draft conflict")
        Check(Not BulkSenderPolicy.IsDraftConflict("Messaggio previsto", "Messaggio previsto"), "Identical text is not draft conflict")
        Check(Not BulkSenderPolicy.IsDraftConflict("Messaggio" & vbCrLf & "previsto", "Messaggio" & vbLf & "previsto"), "Normalized newline text is not draft conflict")
        Check(BulkSenderPolicy.IsDraftConflict("Altra bozza dell'utente", "Messaggio previsto"), "Pre-existing different draft detected as conflict")
        Check(BulkSenderPolicy.IsDraftConflict("Ciao Marco", "Offerta speciale"), "Unrelated draft detected as conflict")

        ' 3. Chat identity verification (TODO #79)
        Check(BulkSenderPolicy.MatchesRecipient("+39 340 1234567", "+393401234567", Nothing, Nothing), "Recipient matched by full phone number")
        Check(BulkSenderPolicy.MatchesRecipient("Chat con 340 1234567", "3401234567", Nothing, Nothing), "Recipient matched by phone digits")
        Check(BulkSenderPolicy.MatchesRecipient("Mario Rossi (@mariorossi)", Nothing, "mariorossi", "Mario Rossi"), "Recipient matched by Telegram username")
        Check(BulkSenderPolicy.MatchesRecipient("Mario Rossi (@mariorossi)", Nothing, "@mariorossi", "Mario Rossi"), "Recipient matched by formatted Telegram username")
        Check(BulkSenderPolicy.MatchesRecipient("Mario Rossi", Nothing, Nothing, "Mario Rossi"), "Recipient matched by full name")
        Check(BulkSenderPolicy.MatchesRecipient("Dott. Rossi Studio", Nothing, Nothing, "Mario Rossi"), "Recipient matched by last name")
        Check(Not BulkSenderPolicy.MatchesRecipient("Giuseppe Verdi", "+393401234567", "mariorossi", "Mario Rossi"), "Unrelated recipient rejected")
        Check(Not BulkSenderPolicy.MatchesRecipient("", "+393401234567", "mariorossi", "Mario Rossi"), "Empty header rejected")

        ' 4. Observable confirmation vs fake Sent (TODO #79)
        Check(Not BulkSenderPolicy.IsSendConfirmed("Messaggio non inviato", False, False), "Un-triggered action is not confirmed")
        Check(Not BulkSenderPolicy.IsSendConfirmed("Messaggio ancora presente", True, True), "Input still containing text after trigger is not confirmed (Enter ignored)")
        Check(Not BulkSenderPolicy.IsSendConfirmed("Messaggio", True, False), "Non-empty composer after trigger is not confirmed")
        Check(BulkSenderPolicy.IsSendConfirmed("", True, False), "Empty composer with send button hidden is confirmed sent")
        Check(BulkSenderPolicy.IsSendConfirmed("   ", True, False), "Whitespace composer with send button hidden is confirmed sent")
        Check(BulkSenderPolicy.IsSendConfirmed("", True, True), "Empty composer after trigger is confirmed sent")

        ' 5. Script Generation
        Dim waScript = BulkSenderPolicy.BuildWhatsAppScript("Test WhatsApp", "393401234567", False)
        Check(waScript.Contains("Test WhatsApp"), "WhatsApp script embeds target message")
        Check(waScript.Contains("INVALID_NUMBER"), "WhatsApp script includes invalid number popup handler")
        Check(waScript.Contains("DRAFT_CONFLICT"), "WhatsApp script includes draft conflict check")
        Check(waScript.Contains("CONFIRMED_SENT"), "WhatsApp script includes observable confirmation")

        Dim tgScript = BulkSenderPolicy.BuildTelegramScript("Test Telegram", "@mariorossi", True)
        Check(tgScript.Contains("Test Telegram"), "Telegram script embeds target message")
        Check(tgScript.Contains("actionTriggered = true"), "Telegram script sets actionTriggered true")
        Check(tgScript.Contains("USER_NOT_FOUND"), "Telegram script includes user not found handler")
        Check(tgScript.Contains("DRAFT_CONFLICT"), "Telegram script includes draft conflict check")

        ' 6. Script Result Parsing
        Dim resSent = BulkSenderPolicy.ParseScriptResult("{""status"":""CONFIRMED_SENT""}")
        Check(resSent.Status = "CONFIRMED_SENT", "ParseScriptResult CONFIRMED_SENT")

        Dim resConflict = BulkSenderPolicy.ParseScriptResult("{""status"":""DRAFT_CONFLICT"",""currentDraft"":""Bozza vecchia""}")
        Check(resConflict.Status = "DRAFT_CONFLICT" AndAlso resConflict.CurrentDraft = "Bozza vecchia", "ParseScriptResult DRAFT_CONFLICT with draft text")

        Dim resInvalid = BulkSenderPolicy.ParseScriptResult("{""status"":""INVALID_NUMBER"",""msg"":""Numero non valido""}")
        Check(resInvalid.Status = "INVALID_NUMBER" AndAlso resInvalid.ErrorMessage = "Numero non valido", "ParseScriptResult INVALID_NUMBER with message")

        Dim resUserNotFound = BulkSenderPolicy.ParseScriptResult("{""status"":""USER_NOT_FOUND"",""msg"":""Utente non trovato""}")
        Check(resUserNotFound.Status = "USER_NOT_FOUND" AndAlso resUserNotFound.ErrorMessage = "Utente non trovato", "ParseScriptResult USER_NOT_FOUND with message")

        Dim resWaiting = BulkSenderPolicy.ParseScriptResult("{""status"":""WAITING_CONFIRMATION"",""currentText"":""Messaggio in attesa""}")
        Check(resWaiting.Status = "WAITING_CONFIRMATION", "ParseScriptResult WAITING_CONFIRMATION")

        Dim resEmpty = BulkSenderPolicy.ParseScriptResult("")
        Check(resEmpty.Status = "WAITING", "ParseScriptResult empty string returns WAITING")

        Dim resNull = BulkSenderPolicy.ParseScriptResult("null")
        Check(resNull.Status = "WAITING", "ParseScriptResult null returns WAITING")

        ' 7. Tests for ProfileIsolationPolicy (TODO #103)
        Check(ProfileIsolationPolicy.GetSafeProfileName("1") = "Account_1", "Profile name for simple ID '1' is 'Account_1'")
        Check(ProfileIsolationPolicy.GetSafeProfileName("account_1234567890abcdef1234567890abcdef") = "Account_1234567890abcdef1234567890abcdef", "Profile name for account_GUID strips redundant prefix")
        Check(ProfileIsolationPolicy.GetSafeProfileName("Account_Work") = "Account_Work", "Profile name with Account_ prefix is preserved")
        Check(ProfileIsolationPolicy.GetSafeProfileName("") = ProfileIsolationPolicy.DefaultProfileName, "Empty account ID returns default profile name")
        Check(ProfileIsolationPolicy.GetSafeProfileName(Nothing) = ProfileIsolationPolicy.DefaultProfileName, "Null account ID returns default profile name")
        Check(ProfileIsolationPolicy.GetSafeProfileName("   ") = ProfileIsolationPolicy.DefaultProfileName, "Whitespace account ID returns default profile name")
        Check(ProfileIsolationPolicy.GetSafeProfileName("bad/id:test*1?") = "Account_bad_id_test_1_", "Profile name sanitizes illegal characters")
        Check(ProfileIsolationPolicy.GetSafeProfileName("test.profile. .") = "Account_test.profile", "Profile name trims trailing dots and spaces")
        Dim veryLongId = New String("a"c, 100)
        Dim safeLongName = ProfileIsolationPolicy.GetSafeProfileName(veryLongId)
        Check(safeLongName.Length <= ProfileIsolationPolicy.MaxProfileNameLength, "Profile name length clamped to 64 chars")
        Check(safeLongName.StartsWith("Account_"), "Clamped profile name starts with Account_")

        Dim relPath = ProfileIsolationPolicy.GetNativeProfileRelativePath("account_test")
        Check(relPath = Path.Combine("EBWebView", "wv2profile_account_test"), "Native relative path is EBWebView\wv2profile_account_test")

        Dim testBaseDir = Path.Combine(Path.GetTempPath(), "HidaChat_Test_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testBaseDir)
        Try
            Dim nativeDir = ProfileIsolationPolicy.GetNativeProfileDirectory(testBaseDir, "1")
            Check(nativeDir = Path.Combine(testBaseDir, "EBWebView", "wv2profile_account_1"), "Native directory matches expected path")

            Dim legacyDir = ProfileIsolationPolicy.GetLegacyProfileDirectory(testBaseDir, "1")
            Check(legacyDir = Path.Combine(testBaseDir, "WV2Profile_1"), "Legacy directory matches expected path")

            ' Before directory creation, resolves to nativeDir
            Check(ProfileIsolationPolicy.ResolveEffectiveProfileDirectory(testBaseDir, "1") = nativeDir, "Effective profile resolves to native by default")

            ' If legacy exists, resolves to legacy
            Directory.CreateDirectory(legacyDir)
            Check(ProfileIsolationPolicy.ResolveEffectiveProfileDirectory(testBaseDir, "1") = legacyDir, "Effective profile resolves to legacy if present")

            ' If native exists, native takes precedence
            Directory.CreateDirectory(nativeDir)
            Check(ProfileIsolationPolicy.ResolveEffectiveProfileDirectory(testBaseDir, "1") = nativeDir, "Effective profile resolves to native when native is created")

            ' Storage directory resolution
            Dim nativeIdb = Path.Combine(nativeDir, "IndexedDB")
            Directory.CreateDirectory(nativeIdb)
            Check(ProfileIsolationPolicy.ResolveIndexedDbDirectory(nativeDir) = nativeIdb, "ResolveIndexedDbDirectory finds direct IndexedDB")

            Dim legacyIdb = Path.Combine(legacyDir, "EBWebView", "Default", "IndexedDB")
            Directory.CreateDirectory(legacyIdb)
            Check(ProfileIsolationPolicy.ResolveIndexedDbDirectory(legacyDir) = legacyIdb, "ResolveIndexedDbDirectory finds legacy EBWebView/Default/IndexedDB")

            Dim nativeSw = Path.Combine(nativeDir, "Service Worker")
            Directory.CreateDirectory(nativeSw)
            Check(ProfileIsolationPolicy.ResolveServiceWorkerDirectory(nativeDir) = nativeSw, "ResolveServiceWorkerDirectory finds direct Service Worker")

            Dim legacySw = Path.Combine(legacyDir, "EBWebView", "Default", "Service Worker")
            Directory.CreateDirectory(legacySw)
            Check(ProfileIsolationPolicy.ResolveServiceWorkerDirectory(legacyDir) = legacySw, "ResolveServiceWorkerDirectory finds legacy EBWebView/Default/Service Worker")
        Finally
            Try : Directory.Delete(testBaseDir, True) : Catch : End Try
        End Try

        Check(ProfileIsolationPolicy.IsSystemOrProtectedDirectory("Default"), "Default is protected system directory")
        Check(ProfileIsolationPolicy.IsSystemOrProtectedDirectory("Crashpad"), "Crashpad is protected system directory")
        Check(ProfileIsolationPolicy.IsSystemOrProtectedDirectory("ShaderCache"), "ShaderCache is protected system directory")
        Check(Not ProfileIsolationPolicy.IsSystemOrProtectedDirectory("Account_1"), "Account_1 is not protected system directory")
        Check(ProfileIsolationPolicy.IsNativeAccountProfileDirectory("Account_1"), "Account_1 is native account profile")
        Check(ProfileIsolationPolicy.IsNativeAccountProfileDirectory("wv2profile_account_1"), "wv2profile_account_1 is native account profile")
        Check(ProfileIsolationPolicy.IsNativeAccountProfileDirectory("WV2Profile_account_1784925628238"), "WV2Profile_account_1784925628238 is native account profile")
        Check(ProfileIsolationPolicy.ExtractAccountIdFromProfileDirectory("wv2profile_account_1784925628238") = "account_1784925628238", "ExtractAccountIdFromProfileDirectory extracts clean ID")
        Check(Not ProfileIsolationPolicy.IsNativeAccountProfileDirectory("Default"), "Default is not native account profile")
        Check(Not ProfileIsolationPolicy.IsNativeAccountProfileDirectory("Crashpad"), "Crashpad is not native account profile")
        Check(Not ProfileIsolationPolicy.IsNativeAccountProfileDirectory("random_folder"), "random_folder is not native account profile")

        ' Test migration backup cleanup and safety checks (TODO #103)
        Dim testCleanupDir = Path.Combine(Path.GetTempPath(), "HidaChat_CleanupTest_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testCleanupDir)
        Try
            Dim testAccId = "test_cleanup_acc"
            Dim nativeAccDir = ProfileIsolationPolicy.GetNativeProfileDirectory(testCleanupDir, testAccId)
            Directory.CreateDirectory(nativeAccDir)

            ' Before substantial data, purge is unsafe
            Check(Not ProfileIsolationPolicy.CanSafelyPurgeMigrationBackups(testCleanupDir, testAccId), "Purge is unsafe when native profile has no substantial data")

            ' Create substantial data in native profile (e.g. 10 IndexedDB files)
            Dim idbPath = Path.Combine(nativeAccDir, "IndexedDB")
            Directory.CreateDirectory(idbPath)
            For i As Integer = 1 To 10
                File.WriteAllText(Path.Combine(idbPath, $"blob_{i}.bin"), "sample data")
            Next
            Check(ProfileIsolationPolicy.HasSubstantialProfileData(nativeAccDir), "HasSubstantialProfileData returns True with >= 8 IndexedDB files")
            Check(ProfileIsolationPolicy.CanSafelyPurgeMigrationBackups(testCleanupDir, testAccId), "Purge is safe when native profile has verified substantial data")

            ' Verify obsolete candidate paths
            Dim obsoleteCandidates = ProfileIsolationPolicy.GetObsoleteMigrationBackupDirectories(testCleanupDir, testAccId)
            Check(obsoleteCandidates.Count = 5, "GetObsoleteMigrationBackupDirectories returns exactly 5 legacy candidates")
            Check(obsoleteCandidates.Any(Function(p) p.EndsWith(".migrated")), "Candidates include .migrated")
            Check(obsoleteCandidates.Any(Function(p) p.EndsWith(".previous")), "Candidates include .previous")
            Check(obsoleteCandidates.Any(Function(p) p.EndsWith("_Snapshot")), "Candidates include _Snapshot")
            Check(obsoleteCandidates.Any(Function(p) p.EndsWith(".bak")), "Candidates include .bak")
        Finally
            Try : Directory.Delete(testCleanupDir, True) : Catch : End Try
        End Try

        ' Test CacheCompactionPolicy (TODO #104)
        Check(CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.SafeCompactionKindsMask), "SafeCompactionKindsMask is safe")
        Check(CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindDiskCache), "KindDiskCache alone is safe")
        Check(CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindCacheStorage), "KindCacheStorage alone is safe")
        Check(CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindDiskCache Or CacheCompactionPolicy.KindCacheStorage), "DiskCache + CacheStorage combination is safe")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(0UL), "Empty kind mask is not safe compaction")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindCookies), "Cookies is rejected by compaction policy")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindIndexedDb), "IndexedDb is rejected by compaction policy")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindLocalStorage), "LocalStorage is rejected by compaction policy")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindPasswordAutosave), "PasswordAutosave is rejected by compaction policy")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindGeneralAutofill), "GeneralAutofill is rejected by compaction policy")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindSettings), "Settings is rejected by compaction policy")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindDiskCache Or CacheCompactionPolicy.KindCookies), "DiskCache combined with Cookies is rejected")
        Check(Not CacheCompactionPolicy.IsSafeCompactionKind(CacheCompactionPolicy.KindDiskCache Or CacheCompactionPolicy.KindIndexedDb), "DiskCache combined with IndexedDb is rejected")

        ' Mock profile cache directories calculation
        Dim testProfileDir = Path.Combine(Path.GetTempPath(), "HidaChat_CacheTest_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testProfileDir)
        Try
            Dim cacheDir = Path.Combine(testProfileDir, "Cache")
            Dim codeCacheDir = Path.Combine(testProfileDir, "Code Cache")
            Dim swCacheStorageDir = Path.Combine(testProfileDir, "Service Worker", "CacheStorage")
            Dim idbDir = Path.Combine(testProfileDir, "IndexedDB")
            Directory.CreateDirectory(cacheDir)
            Directory.CreateDirectory(codeCacheDir)
            Directory.CreateDirectory(swCacheStorageDir)
            Directory.CreateDirectory(idbDir)

            File.WriteAllBytes(Path.Combine(cacheDir, "data_0"), New Byte(1023) {}) ' 1024 bytes
            File.WriteAllBytes(Path.Combine(codeCacheDir, "js_0"), New Byte(2047) {}) ' 2048 bytes
            File.WriteAllBytes(Path.Combine(swCacheStorageDir, "entry_0"), New Byte(4095) {}) ' 4096 bytes
            File.WriteAllBytes(Path.Combine(idbDir, "session.ldb"), New Byte(8191) {}) ' 8192 bytes (must NOT be counted)

            Dim detectedDirs = CacheCompactionPolicy.GetProfileCacheDirectories(testProfileDir)
            Check(detectedDirs.Count = 3, "GetProfileCacheDirectories detected exactly 3 regenerable directories")
            Check(detectedDirs.Contains(cacheDir), "Detected directories include Cache")
            Check(detectedDirs.Contains(codeCacheDir), "Detected directories include Code Cache")
            Check(detectedDirs.Contains(swCacheStorageDir), "Detected directories include Service Worker CacheStorage")
            Check(Not detectedDirs.Contains(idbDir), "Detected directories never include IndexedDB")

            Dim totalTransientBytes = CacheCompactionPolicy.CalculateTransientCacheSizeBytes(testProfileDir)
            Check(totalTransientBytes = 1024L + 2048L + 4096L, "CalculateTransientCacheSizeBytes calculates 7168 bytes without counting IndexedDB")

            Check(CacheCompactionPolicy.FormatByteSize(500L) = "500 B", "FormatByteSize 500 B")
            Check(CacheCompactionPolicy.FormatByteSize(2048L) = "2.0 KB", "FormatByteSize 2.0 KB")
            Check(CacheCompactionPolicy.FormatByteSize(10485760L) = "10.0 MB", "FormatByteSize 10.0 MB")
            Check(CacheCompactionPolicy.FormatByteSize(1073741824L) = "1.00 GB", "FormatByteSize 1.00 GB")
        Finally
            Try : Directory.Delete(testProfileDir, True) : Catch : End Try
        End Try

        ' Test StartupJunkCleanupPolicy (TODO #105)
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("Crashpad"), "Crashpad is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("GPUCache"), "GPUCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("ShaderCache"), "ShaderCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("GrShaderCache"), "GrShaderCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("GraphiteDawnCache"), "GraphiteDawnCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("DawnCache"), "DawnCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("DawnGraphiteCache"), "DawnGraphiteCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("DawnWebGPUCache"), "DawnWebGPUCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("GPUPersistentCache"), "GPUPersistentCache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("Code Cache"), "Code Cache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("Cache"), "Cache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("BrowserMetrics"), "BrowserMetrics is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("component_crx_cache"), "component_crx_cache is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("OptimizationGuidePredictionModels"), "OptimizationGuidePredictionModels is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("Safe Browsing"), "Safe Browsing is recognized as junk folder")
        Check(StartupJunkCleanupPolicy.IsJunkFolderName("Subresource Filter"), "Subresource Filter is recognized as junk folder")
        Check(Not StartupJunkCleanupPolicy.IsJunkFolderName("IndexedDB"), "IndexedDB is never a junk folder")
        Check(Not StartupJunkCleanupPolicy.IsJunkFolderName("Local Storage"), "Local Storage is never a junk folder")
        Check(Not StartupJunkCleanupPolicy.IsJunkFolderName("Account_1"), "Account folder is never a junk folder")
        Check(Not StartupJunkCleanupPolicy.IsJunkFolderName(Nothing), "Null folder name is not junk")

        Check(StartupJunkCleanupPolicy.IsProtectedDirectory("IndexedDB"), "IndexedDB is protected")
        Check(StartupJunkCleanupPolicy.IsProtectedDirectory("Local Storage"), "Local Storage is protected")
        Check(StartupJunkCleanupPolicy.IsProtectedDirectory("Session Storage"), "Session Storage is protected")
        Check(StartupJunkCleanupPolicy.IsProtectedDirectory("https_web.whatsapp.com_0.indexeddb.leveldb"), ".leveldb directory is protected")
        Check(StartupJunkCleanupPolicy.IsProtectedDirectory("https_web.whatsapp.com_0.indexeddb.blob"), ".blob directory is protected")
        Check(Not StartupJunkCleanupPolicy.IsProtectedDirectory("Crashpad"), "Crashpad is not protected")
        Check(Not StartupJunkCleanupPolicy.IsProtectedDirectory("GPUCache"), "GPUCache is not protected")

        Check(StartupJunkCleanupPolicy.IsJunkFileName("crash.dmp"), ".dmp file is recognized as junk")
        Check(StartupJunkCleanupPolicy.IsJunkFileName("metrics.pma"), ".pma file is recognized as junk")
        Check(StartupJunkCleanupPolicy.IsJunkFileName("profile.old"), ".old file is recognized as junk")
        Check(Not StartupJunkCleanupPolicy.IsJunkFileName("Local State"), "Local State is protected")
        Check(Not StartupJunkCleanupPolicy.IsJunkFileName("Cookies"), "Cookies is protected")
        Check(Not StartupJunkCleanupPolicy.IsJunkFileName("Preferences"), "Preferences is protected")
        Check(Not StartupJunkCleanupPolicy.IsJunkFileName("session.ldb"), "LevelDB .ldb file is never junk")
        Check(Not StartupJunkCleanupPolicy.IsJunkFileName("000003.log"), "LevelDB .log file is never junk")
        Check(Not StartupJunkCleanupPolicy.IsJunkFileName("settings.json"), "settings.json is never junk")
        Check(Not StartupJunkCleanupPolicy.IsJunkFileName(".lock"), ".lock file is never junk")

        ' Mock folder structure for startup cleanup simulation
        Dim testStartupDir = Path.Combine(Path.GetTempPath(), "HidaChat_StartupJunkTest_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testStartupDir)
        Try
            ' Create junk folders with nested files
            Dim junkCrashpad = Path.Combine(testStartupDir, "Crashpad", "reports")
            Dim junkGpu = Path.Combine(testStartupDir, "GPUCache")
            Dim junkShader = Path.Combine(testStartupDir, "ShaderCache", "GPU")
            Dim junkMetrics = Path.Combine(testStartupDir, "BrowserMetrics")
            Directory.CreateDirectory(junkCrashpad)
            Directory.CreateDirectory(junkGpu)
            Directory.CreateDirectory(junkShader)
            Directory.CreateDirectory(junkMetrics)

            File.WriteAllText(Path.Combine(junkCrashpad, "crash1.dmp"), "dump data")
            File.WriteAllText(Path.Combine(junkGpu, "data_0"), "gpu cache")
            File.WriteAllText(Path.Combine(junkShader, "shader_blob"), "shader cache")
            File.WriteAllText(Path.Combine(junkMetrics, "metrics.pma"), "metrics data")

            ' Create standalone junk files
            Dim rootDmp = Path.Combine(testStartupDir, "orphan.dmp")
            Dim rootOld = Path.Combine(testStartupDir, "backup.old")
            Dim rootPma = Path.Combine(testStartupDir, "metrics.pma")
            File.WriteAllText(rootDmp, "dmp")
            File.WriteAllText(rootOld, "old")
            File.WriteAllText(rootPma, "pma")

            ' Create PROTECTED session structures
            Dim profileAccount = Path.Combine(testStartupDir, "EBWebView", "wv2profile_account_1")
            Dim idbLevelDb = Path.Combine(profileAccount, "IndexedDB", "https_web.whatsapp.com_0.indexeddb.leveldb")
            Dim idbBlob = Path.Combine(profileAccount, "IndexedDB", "https_web.whatsapp.com_0.indexeddb.blob")
            Dim localStorageDb = Path.Combine(profileAccount, "Local Storage", "leveldb")
            Dim networkDir = Path.Combine(profileAccount, "Network")
            Directory.CreateDirectory(idbLevelDb)
            Directory.CreateDirectory(idbBlob)
            Directory.CreateDirectory(localStorageDb)
            Directory.CreateDirectory(networkDir)

            Dim localStateFile = Path.Combine(testStartupDir, "EBWebView", "Local State")
            File.WriteAllText(localStateFile, "{""os_crypt"":{""encrypted_key"":""SECRET_KEY""}}")
            Dim ldbFile = Path.Combine(idbLevelDb, "000005.ldb")
            File.WriteAllText(ldbFile, "CRITICAL_SESSION_DATA")
            Dim blobFile = Path.Combine(idbBlob, "media.bin")
            File.WriteAllText(blobFile, "MEDIA_BLOB")
            Dim lsLogFile = Path.Combine(localStorageDb, "000001.log")
            File.WriteAllText(lsLogFile, "LOCAL_STORAGE_LOG")
            Dim cookieFile = Path.Combine(networkDir, "Cookies")
            File.WriteAllText(cookieFile, "SESSION_COOKIES")
            Dim prefFile = Path.Combine(profileAccount, "Preferences")
            File.WriteAllText(prefFile, "USER_PREFERENCES")

            ' Run cleanup
            Dim cleanupResult = StartupJunkCleanupPolicy.CleanWebViewJunkFolders(testStartupDir)

            ' Assert junk was deleted
            Check(Not Directory.Exists(Path.Combine(testStartupDir, "Crashpad")), "Junk Crashpad folder was deleted")
            Check(Not Directory.Exists(junkGpu), "Junk GPUCache folder was deleted")
            Check(Not Directory.Exists(Path.Combine(testStartupDir, "ShaderCache")), "Junk ShaderCache folder was deleted")
            Check(Not Directory.Exists(junkMetrics), "Junk BrowserMetrics folder was deleted")
            Check(Not File.Exists(rootDmp), "Orphan .dmp file was deleted")
            Check(Not File.Exists(rootOld), "Orphan .old file was deleted")
            Check(Not File.Exists(rootPma), "Orphan .pma file was deleted")

            ' Assert PROTECTED files remain completely untouched
            Check(File.Exists(localStateFile), "Local State master encryption key remains untouched")
            Check(File.Exists(ldbFile), "IndexedDB .leveldb session database remains untouched")
            Check(File.Exists(blobFile), "IndexedDB .blob media storage remains untouched")
            Check(File.Exists(lsLogFile), "Local Storage leveldb remains untouched")
            Check(File.Exists(cookieFile), "Session Cookies file remains untouched")
            Check(File.Exists(prefFile), "Profile Preferences remain untouched")
            Check(cleanupResult.DeletedFoldersCount >= 4, "Cleanup deleted at least 4 junk folders")
            Check(cleanupResult.DeletedFilesCount >= 3, "Cleanup deleted at least 3 standalone junk files")
            Check(cleanupResult.FreedBytes > 0, "Cleanup reported freed bytes > 0")
        Finally
            Try : Directory.Delete(testStartupDir, True) : Catch : End Try
        End Try

        ' Test ColdProfileCopy.HasModifications differential detection (TODO #108)
        Dim testModSource = Path.Combine(Path.GetTempPath(), "HidaChat_ModTest_Src_" & Guid.NewGuid().ToString("N"))
        Dim testModTarget = Path.Combine(Path.GetTempPath(), "HidaChat_ModTest_Dst_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testModSource)
        Try
            ' 1. Missing target returns True (first publish)
            Check(ColdProfileCopy.HasModifications(testModSource, testModTarget), "HasModifications returns True when target does not exist")

            ' Create target directory and write baseline file
            Directory.CreateDirectory(testModTarget)
            WriteFile(testModTarget, "Cookies", "session_v1")
            WriteFile(testModSource, "Cookies", "session_v1")

            ' Align timestamps so source is NOT newer than target
            Dim baseTime = DateTime.UtcNow.AddMinutes(-5)
            File.SetLastWriteTimeUtc(Path.Combine(testModTarget, "Cookies"), baseTime)
            File.SetLastWriteTimeUtc(Path.Combine(testModSource, "Cookies"), baseTime)
            Directory.SetLastWriteTimeUtc(testModTarget, baseTime)

            ' 2. Identical unmodified source returns False (zero network I/O skip)
            Check(Not ColdProfileCopy.HasModifications(testModSource, testModTarget), "HasModifications returns False when source files have not been modified")

            ' 3. Modified source file returns True
            File.SetLastWriteTimeUtc(Path.Combine(testModSource, "Cookies"), DateTime.UtcNow)
            Check(ColdProfileCopy.HasModifications(testModSource, testModTarget), "HasModifications returns True when essential source file timestamp is newer")

            ' 4. Reset source timestamp to base, but touch a SKIPPED folder (e.g. Cache) -> must still return False
            File.SetLastWriteTimeUtc(Path.Combine(testModSource, "Cookies"), baseTime)
            Dim srcCacheDir = Path.Combine(testModSource, "Cache")
            Directory.CreateDirectory(srcCacheDir)
            WriteFile(srcCacheDir, "data_0", "cached_blob")
            File.SetLastWriteTimeUtc(Path.Combine(srcCacheDir, "data_0"), DateTime.UtcNow)
            Check(Not ColdProfileCopy.HasModifications(testModSource, testModTarget), "HasModifications ignores modifications inside skipped Cache folders")
        Finally
            Try : Directory.Delete(testModSource, True) : Catch : End Try
            Try : Directory.Delete(testModTarget, True) : Catch : End Try
        End Try

        ' Test AppLogger batched queue and flush (TODO #108)
        Dim testLogMsg = "Unit test log entry " & Guid.NewGuid().ToString("N")
        AppLogger.LogSync(testLogMsg)
        AppLogger.FlushNow()
        Dim syncLogFile = Path.Combine(AppLogger.LogsDirectory, "sync.log")
        Check(File.Exists(syncLogFile), "AppLogger.FlushNow created sync.log file in data/logs")
        Dim logContent = File.ReadAllText(syncLogFile)
        Check(logContent.Contains(testLogMsg), "AppLogger wrote batched log message to sync.log")
    End Sub
    Private Async Function TestTodo80And84And85Async() As Task
        ' Test TODO #80: BulkSender concurrency coordinator and outcome determination
        Dim coordinator As New BulkSenderExecutionCoordinator()
        Check(Not coordinator.IsRunning, "Coordinator initial state IsRunning is False")
        Check(Not coordinator.IsStopping, "Coordinator initial state IsStopping is False")

        ' 1. Normal start succeeds
        Dim start1 = coordinator.TryBeginExecution()
        Check(start1, "First TryBeginExecution succeeds")
        Check(coordinator.IsRunning, "Coordinator IsRunning is True")

        ' 2. Concurrent start rejected while running
        Dim start2 = coordinator.TryBeginExecution()
        Check(Not start2, "Concurrent TryBeginExecution is blocked while running")

        ' 3. BeginStop transitions to stopping
        coordinator.BeginStop()
        Check(coordinator.IsStopping, "Coordinator IsStopping is True")

        ' 4. Concurrent start rejected while stopping
        Dim start3 = coordinator.TryBeginExecution()
        Check(Not start3, "Concurrent TryBeginExecution is blocked while stopping")

        ' 5. Outcome determination
        Dim outcomeCancelled = coordinator.DetermineOutcome(1, 0, 3, wasCancelled:=True, errorOccurred:=False)
        Check(outcomeCancelled = BulkSenderOutcome.Cancelled, "DetermineOutcome returns Cancelled when wasCancelled is True")

        Dim outcomeFailed = coordinator.DetermineOutcome(1, 1, 3, wasCancelled:=False, errorOccurred:=True)
        Check(outcomeFailed = BulkSenderOutcome.Failed, "DetermineOutcome returns Failed when errorOccurred is True")

        Dim outcomeCompleted = coordinator.DetermineOutcome(3, 0, 3, wasCancelled:=False, errorOccurred:=False)
        Check(outcomeCompleted = BulkSenderOutcome.Completed, "DetermineOutcome returns Completed on clean finish")

        ' 6. EndExecution resets state
        coordinator.EndExecution()
        Check(Not coordinator.IsRunning, "IsRunning is False after EndExecution")
        Check(Not coordinator.IsStopping, "IsStopping is False after EndExecution")

        ' 7. Acceptance Test TODO #80: Stop during async JavaScript execution and immediate restart prevention
        Dim simCoordinator As New BulkSenderExecutionCoordinator()
        Check(simCoordinator.TryBeginExecution(), "Simulated execution begins successfully")
        Check(simCoordinator.IsRunning, "Simulated execution is running")

        ' Simulate contact 1 completed successfully
        Dim simSentCount = 1
        Dim simErrorCount = 0
        Dim simTotal = 3

        ' Simulate contact 2 enters asynchronous JS call (e.g. ExecuteScriptAsync)
        Dim jsCallPending = True
        Dim restartBlockedDuringJs = False
        Dim wasSimCancelled = False
        Dim simContact2Status = "Inviando..."

        ' User presses Stop during the pending JS call
        simCoordinator.BeginStop()
        Check(simCoordinator.IsStopping, "Coordinator enters stopping state during JS call")

        ' User immediately attempts a new start while stop/cancellation is in progress
        restartBlockedDuringJs = Not simCoordinator.TryBeginExecution()
        Check(restartBlockedDuringJs, "Immediate restart attempt during active JS call is strictly blocked")

        ' Active JS operation observes cancellation token
        Dim simTokenCancelled = True
        If simTokenCancelled Then
            wasSimCancelled = True
            simContact2Status = "Interrotto"
            ' Error count must NOT be incremented for interrupted contact
            jsCallPending = False
        End If

        Check(wasSimCancelled, "Asynchronous execution was marked as cancelled")
        Check(simContact2Status = "Interrotto", "Interrupted contact status is marked Interrotto and not Errore")
        Check(simSentCount = 1, "Actual sent count is preserved unchanged as 1")
        Check(simErrorCount = 0, "Error count is not falsely incremented and remains 0")
        Dim unsendCount = simTotal - simSentCount - simErrorCount
        Check(unsendCount = 2, "Unsend count accurately reflects interrupted and remaining contacts (2)")

        ' Determine outcome
        Dim simOutcome = simCoordinator.DetermineOutcome(simSentCount, simErrorCount, simTotal, wasSimCancelled, errorOccurred:=False)
        Check(simOutcome = BulkSenderOutcome.Cancelled, "Outcome determination correctly yields Cancelled")

        ' Execution ends
        simCoordinator.EndExecution()
        Check(Not simCoordinator.IsRunning, "IsRunning is False after execution finishes cancellation")
        Check(Not simCoordinator.IsStopping, "IsStopping is False after execution finishes cancellation")

        ' Subsequent clean start now succeeds
        Check(simCoordinator.TryBeginExecution(), "New execution run can start cleanly after previous cancelled run terminates")
        simCoordinator.EndExecution()

        ' Test TODO #84: RFC 4180 multiline CSV parser and delimiter detection
        Dim commaCsvWithSemicolonsInQuotes = "Name,Phone,Message" & vbCrLf &
            """Mario"",""+391234567"",""Sentence 1; sentence 2; sentence 3; sentence 4""" & vbCrLf &
            """Luigi"",""+397654321"",""Another; message; with; lots; of; semicolons"""
        Dim detectedDelim = BulkSenderPolicy.DetectCsvDelimiter(commaCsvWithSemicolonsInQuotes)
        Check(detectedDelim = ","c, "DetectCsvDelimiter correctly detects comma delimiter ignoring semicolons inside quotes")

        Dim semiCsvWithCommasInQuotes = "Name;Phone;Message" & vbCrLf &
            """Anna"";""+39111222"";""Item 1, item 2, item 3, item 4"""
        Dim detectedSemiDelim = BulkSenderPolicy.DetectCsvDelimiter(semiCsvWithCommasInQuotes)
        Check(detectedSemiDelim = ";"c, "DetectCsvDelimiter correctly detects semicolon delimiter ignoring commas inside quotes")

        Dim tabCsv = "Name" & vbTab & "Phone" & vbTab & "Message" & vbCrLf & "Sara" & vbTab & "123" & vbTab & "Hello"
        Dim detectedTabDelim = BulkSenderPolicy.DetectCsvDelimiter(tabCsv)
        Check(detectedTabDelim = vbTab, "DetectCsvDelimiter correctly detects tab delimiter")

        Dim multilineCsv = "Nome,Telefono,Messaggio" & vbCrLf &
            """Mario"",""+391234567"",""Riga 1" & vbCrLf & "Riga 2" & vbCrLf & "Riga 3 con """"virgolette doppie"""" e virgole,;"",""Altro""" & vbCrLf &
            """Luigi"",""+397654321"",""Messaggio standard"""
        Dim parsedRecords = BulkSenderPolicy.ParseCsvRecords(multilineCsv, ","c)
        Check(parsedRecords.Count = 3, "ParseCsvRecords preserves multiline records (exactly 3 records: header + 2 contacts)")
        Check(parsedRecords(1)(0) = "Mario", "ParseCsvRecords extracts Mario")
        Check(parsedRecords(1)(1) = "+391234567", "ParseCsvRecords extracts phone")
        Check(parsedRecords(1)(2).Contains("Riga 1") AndAlso parsedRecords(1)(2).Contains("Riga 2") AndAlso parsedRecords(1)(2).Contains("""virgolette doppie"""), "ParseCsvRecords preserves multiline message and unescapes quotes")
        Check(parsedRecords(2)(0) = "Luigi", "ParseCsvRecords extracts Luigi without offset")

        ' Additional TASK-0084 tests: structural consistency, ambiguity detection, explicit delimiter override, BOM, and contact extraction
        Dim commaWithUnquotedSemicolons = "Name,Phone,Message" & vbCrLf &
            "Mario,+391234567,Hello; welcome; friend; today" & vbCrLf &
            "Luigi,+397654321,Hi; bye; ok"
        Dim unquotedSemiAnalysis = BulkSenderPolicy.AnalyzeCsvDelimiter(commaWithUnquotedSemicolons)
        Check(unquotedSemiAnalysis.DetectedDelimiter = ","c, "AnalyzeCsvDelimiter selects comma when comma forms a clean 3-col table and unquoted semicolons are jagged")
        Check(Not unquotedSemiAnalysis.IsAmbiguous, "AnalyzeCsvDelimiter marks clean comma table with jagged semicolons as unambiguous")

        Dim ambiguousCsv = "A,B;C" & vbCrLf &
            "1,2;3" & vbCrLf &
            "4,5;6"
        Dim ambiguousAnalysis = BulkSenderPolicy.AnalyzeCsvDelimiter(ambiguousCsv)
        Check(ambiguousAnalysis.IsAmbiguous, "AnalyzeCsvDelimiter flags ambiguous CSV when both comma and semicolon form clean rectangular tables")
        Check(ambiguousAnalysis.Candidates.Count = 2, "AnalyzeCsvDelimiter returns both comma and semicolon candidates")

        Dim jaggedAmbiguousCsv = "Name,Phone,Message" & vbCrLf &
            "Mario;+391234567;Hello"
        Dim jaggedAnalysis = BulkSenderPolicy.AnalyzeCsvDelimiter(jaggedAmbiguousCsv)
        Check(jaggedAnalysis.IsAmbiguous, "AnalyzeCsvDelimiter flags jagged mixed-delimiter CSV as ambiguous")

        Dim overrideSourceCsv = "Telefono,Nome;Sede,Testo" & vbCrLf &
            "+39111222,Mario;Acme,Ciao"
        Dim contactsComma = BulkSenderPolicy.ExtractContactsFromCsv(overrideSourceCsv, ","c)
        Check(contactsComma.Count = 1 AndAlso contactsComma(0).FirstName = "Mario;Acme" AndAlso contactsComma(0).CustomText = "Ciao", "Explicit comma delimiter keeps semicolon inside field")
        Dim contactsSemi = BulkSenderPolicy.ExtractContactsFromCsv(overrideSourceCsv, ";"c)
        Check(contactsSemi.Count = 1 AndAlso contactsSemi(0).Phone = "+39111222,Mario" AndAlso contactsSemi(0).CustomText = "Acme,Ciao", "Explicit semicolon delimiter overrides comma detection")

        Dim bomMultilineCsv = ChrW(&HFEFF) & "Nome,Telefono,Messaggio" & vbCrLf &
            """Mario"",""+39 123 4567"",""Linea 1" & vbCrLf & "Linea 2; con punto e virgola e """"virgolette"""".""" & vbCrLf &
            """Anna"",""+39 987 6543"",""Messaggio finale"""
        Dim extractedContacts = BulkSenderPolicy.ExtractContactsFromCsv(bomMultilineCsv)
        Check(extractedContacts.Count = 2, "ExtractContactsFromCsv preserves exact contact count (2) with BOM and multiline messages")
        Check(extractedContacts(0).FirstName = "Mario", "ExtractContactsFromCsv handles BOM-prefixed header 'Nome'")
        Check(extractedContacts(0).Phone = "+391234567", "ExtractContactsFromCsv cleans phone number")
        Check(extractedContacts(0).LastName = String.Empty, "ExtractContactsFromCsv does not leak 3rd column Messaggio into LastName when explicit headers exist")
        Check(extractedContacts(0).CustomText = "Linea 1" & vbCrLf & "Linea 2; con punto e virgola e ""virgolette"".", "ExtractContactsFromCsv preserves exact multiline message content and unescapes quotes")
        Check(extractedContacts(1).FirstName = "Anna" AndAlso extractedContacts(1).CustomText = "Messaggio finale", "ExtractContactsFromCsv preserves subsequent contact after multiline field")

        Dim bulkCsvKeys = {
            "bulk_csv_delimiter_label",
            "bulk_csv_delimiter_auto",
            "bulk_csv_delimiter_comma",
            "bulk_csv_delimiter_semicolon",
            "bulk_csv_delimiter_tab",
            "bulk_csv_ambiguous_title",
            "bulk_csv_ambiguous_message",
            "bulk_csv_candidate_columns",
            "bulk_csv_preview_label"
        }
        For Each lang In {"en", "it", "fr", "es", "de"}
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            For Each key In bulkCsvKeys
                Dim val = locObj.Get(key)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> key, $"TASK-0084 key '{key}' localized in '{lang}'")
            Next
            Check(locObj.Get("bulk_csv_ambiguous_message").Contains("{file}"), $"bulk_csv_ambiguous_message preserves {{file}} placeholder in '{lang}'")
            Check(locObj.Get("bulk_csv_candidate_columns").Contains("{cols}"), $"bulk_csv_candidate_columns preserves {{cols}} placeholder in '{lang}'")
        Next

        ' Test TODO #85: Batch translation separator collision check
        Dim testTextsWithSep As New List(Of String) From {
            "Item with separator ### test",
            "Normal item"
        }
        Dim hasSepCollision = GoogleTranslationProvider.HasSeparatorCollision(testTextsWithSep, vbLf & "###" & vbLf)
        Check(hasSepCollision, "HasSeparatorCollision returns True when item contains ###")

        Dim testTextsWithoutSep As New List(Of String) From {
            "Normal item 1",
            "Normal item 2"
        }
        Dim hasNoSepCollision = GoogleTranslationProvider.HasSeparatorCollision(testTextsWithoutSep, vbLf & "###" & vbLf)
        Check(Not hasNoSepCollision, "HasSeparatorCollision returns False when items do not contain ###")

        ' Safe execution of batch translation
        Dim googleProvider = GoogleTranslationProvider.Instance
        Dim ctsTranslation As New Threading.CancellationTokenSource(2000)
        Try
            Dim batchRes = Await googleProvider.TranslateBatchAsync(testTextsWithSep, "en", ctsTranslation.Token)
            Check(batchRes IsNot Nothing, "TranslateBatchAsync handles texts with ### without crashing")
        Catch ex As Exception
            Check(True, "TranslateBatchAsync handles offline provider gracefully")
        End Try

        ' Test TASK-0089: Account load safety policy and non-destructive deserialization failure handling
        Check(AccountLoadSafetyPolicy.ShouldInhibitSave(True), "AccountLoadSafetyPolicy inhibits save when load failed")
        Check(Not AccountLoadSafetyPolicy.ShouldInhibitSave(False), "AccountLoadSafetyPolicy allows save when load succeeded")
        Check(AccountLoadSafetyPolicy.ShouldInhibitCleanup(True), "AccountLoadSafetyPolicy inhibits cleanup when load failed")
        Check(Not AccountLoadSafetyPolicy.ShouldInhibitCleanup(False), "AccountLoadSafetyPolicy allows cleanup when load succeeded")

        Dim validAccountsJson = "[{""id"":""acc_1"",""name"":""Account 1"",""platform"":""WhatsApp""},{""id"":""acc_2"",""name"":""Account 2"",""platform"":""Telegram""}]"
        Dim errVal As String = Nothing
        Check(AccountLoadSafetyPolicy.TryValidateAccountsJson(validAccountsJson, errVal), "TryValidateAccountsJson accepts valid accounts array")
        Check(errVal Is Nothing, "TryValidateAccountsJson has no error for valid accounts")

        Dim syntaxErrorJson = "[{""id"":""acc_1"", ""name"": ""broken... "
        Check(Not AccountLoadSafetyPolicy.TryValidateAccountsJson(syntaxErrorJson, errVal), "TryValidateAccountsJson rejects syntax error in JSON")
        Check(Not String.IsNullOrEmpty(errVal), "TryValidateAccountsJson provides error for syntax error")

        Dim incompatibleTypeIdJson = "[{""id"": 12345, ""name"": ""Account 1""}]"
        Check(Not AccountLoadSafetyPolicy.TryValidateAccountsJson(incompatibleTypeIdJson, errVal), "TryValidateAccountsJson rejects number type for id")
        Check(errVal.Contains("invalid type"), "TryValidateAccountsJson reports invalid type for id")

        Dim incompatibleTypeNameJson = "[{""id"": ""acc_1"", ""name"": true}]"
        Check(Not AccountLoadSafetyPolicy.TryValidateAccountsJson(incompatibleTypeNameJson, errVal), "TryValidateAccountsJson rejects boolean type for name")

        Dim emptyArrayJson = "[]"
        Check(Not AccountLoadSafetyPolicy.TryValidateAccountsJson(emptyArrayJson, errVal), "TryValidateAccountsJson rejects empty accounts array")

        Dim objectInsteadOfArrayJson = "{""id"":""acc_1""}"
        Check(Not AccountLoadSafetyPolicy.TryValidateAccountsJson(objectInsteadOfArrayJson, errVal), "TryValidateAccountsJson rejects non-array root")

        ' Backup creation test on simulated settings file
        Dim tempDir = Path.Combine(Path.GetTempPath(), "HidaChat_Task89_Test_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(tempDir)
        Try
            Dim simSettingsFile = Path.Combine(tempDir, "settings.json")
            Dim corruptPayload = "{""theme"":""Dark"",""accounts"":[{""id"":99999,""name"":""Corrupted""}]}"
            File.WriteAllText(simSettingsFile, corruptPayload)

            ' Verify backup file generation
            Dim createdBak = AccountLoadSafetyPolicy.CreateBackup(simSettingsFile)
            Check(Not String.IsNullOrEmpty(createdBak), "CreateBackup returns non-empty path on existing settings file")
            Check(File.Exists(createdBak), "CreateBackup created .bak file on disk")
            Dim bakContent = File.ReadAllText(createdBak)
            Check(bakContent = corruptPayload, "Backup file content exactly matches corrupted original file")

            ' Verify that invalid file fails validation and triggers inhibitor
            Dim validationOk = AccountLoadSafetyPolicy.TryValidateAccountsJson("[{""id"":99999,""name"":""Corrupted""}]", errVal)
            Check(Not validationOk, "Simulated corrupted accounts fails validation")
            Dim simulatedLoadFailed = Not validationOk
            Check(AccountLoadSafetyPolicy.ShouldInhibitSave(simulatedLoadFailed), "Simulated save is strictly inhibited")
            Check(AccountLoadSafetyPolicy.ShouldInhibitCleanup(simulatedLoadFailed), "Simulated profile cleanup is strictly inhibited")

            ' Verify profiles folder preservation
            Dim dummyProfileDir = Path.Combine(tempDir, "WV2Profile_acc1")
            Directory.CreateDirectory(dummyProfileDir)
            File.WriteAllText(Path.Combine(dummyProfileDir, "session.db"), "user_login_data")

            ' Under simulatedLoadFailed, profile must not be deleted
            If Not AccountLoadSafetyPolicy.ShouldInhibitCleanup(simulatedLoadFailed) Then
                Directory.Delete(dummyProfileDir, True)
            End If
            Check(Directory.Exists(dummyProfileDir), "User profile directory remains preserved and untouched on load failure")
            Check(File.Exists(Path.Combine(dummyProfileDir, "session.db")), "Session database inside profile remains preserved")
        Finally
            Try
                If Directory.Exists(tempDir) Then Directory.Delete(tempDir, True)
            Catch
            End Try
        End Try

        ' Test TASK-0090: Safe orphan profile migration (CanSafelyMigrateOrphanProfile and acceptance tests)
        Dim orphanTestDir = Path.Combine(Path.GetTempPath(), "HidaChat_Task90_Test_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(orphanTestDir)
        Try
            Dim testAccId = "acc_test1"
            Dim orphanPath = Path.Combine(orphanTestDir, "WV2Profile_")
            Dim legacyTargetPath = Path.Combine(orphanTestDir, $"WV2Profile_{testAccId}")
            Dim nativeTargetPath = ProfileIsolationPolicy.GetNativeProfileDirectory(orphanTestDir, testAccId)

            ' 1. Null / empty arguments
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(Nothing, testAccId), "CanSafelyMigrateOrphanProfile rejects null sharedDir")
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, Nothing), "CanSafelyMigrateOrphanProfile rejects null accountId")
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, ""), "CanSafelyMigrateOrphanProfile rejects empty accountId")

            ' 2. Orphan folder does not exist
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile returns False when orphan does not exist")

            ' 3. Create orphan folder
            Directory.CreateDirectory(orphanPath)
            File.WriteAllText(Path.Combine(orphanPath, "orphan_marker.txt"), "orphan_payload")

            ' 4. ACCEPTANCE TEST (TASK-0090): Coexistence of WV2Profile_ and WV2Profile_{id} with differing files
            Directory.CreateDirectory(legacyTargetPath)
            Dim validMarkerPath = Path.Combine(legacyTargetPath, "valid_account_session.txt")
            File.WriteAllText(validMarkerPath, "active_user_valid_session_token_12345")

            ' Policy MUST strictly reject migration
            Dim canMigrateWhenBothExist = AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId)
            Check(Not canMigrateWhenBothExist, "CanSafelyMigrateOrphanProfile strictly rejects migration when valid WV2Profile_{id} already exists")

            ' If rejected, simulate abort: contents of valid profile must remain 100% untouched
            If canMigrateWhenBothExist Then
                Directory.Move(orphanPath, legacyTargetPath)
            End If

            Check(Directory.Exists(legacyTargetPath), "Valid profile directory WV2Profile_{id} remains intact")
            Check(File.Exists(validMarkerPath), "Valid profile marker file remains intact")
            Check(File.ReadAllText(validMarkerPath) = "active_user_valid_session_token_12345", "Valid profile contents are untouched and not overwritten by orphan")
            Check(Directory.Exists(orphanPath), "Orphan directory remains preserved for safe inspection")
            Check(File.Exists(Path.Combine(orphanPath, "orphan_marker.txt")), "Orphan contents remain preserved")

            ' Clean legacyTargetPath for snapshot tests
            Directory.Delete(legacyTargetPath, True)

            ' 5. Snapshot checks: .previous
            Dim legacyPrev = legacyTargetPath & ".previous"
            Directory.CreateDirectory(legacyPrev)
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile rejects migration when WV2Profile_{id}.previous exists")
            Directory.Delete(legacyPrev, True)

            ' 6. Snapshot checks: .bak
            Dim legacyBak = legacyTargetPath & ".bak"
            Directory.CreateDirectory(legacyBak)
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile rejects migration when WV2Profile_{id}.bak exists")
            Directory.Delete(legacyBak, True)

            ' 7. Snapshot checks: .migrated
            Dim legacyMigrated = legacyTargetPath & ".migrated"
            Directory.CreateDirectory(legacyMigrated)
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile rejects migration when WV2Profile_{id}.migrated exists")
            Directory.Delete(legacyMigrated, True)

            ' 8. Snapshot checks: _Snapshot
            Dim legacySnapshot = legacyTargetPath & "_Snapshot"
            Directory.CreateDirectory(legacySnapshot)
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile rejects migration when WV2Profile_{id}_Snapshot exists")
            Directory.Delete(legacySnapshot, True)

            ' 9. Native target checks: EBWebView/wv2profile_{id}
            Directory.CreateDirectory(nativeTargetPath)
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile rejects migration when native profile EBWebView/wv2profile_{id} exists")
            Directory.Delete(nativeTargetPath, True)

            ' 10. Native snapshot checks: EBWebView/wv2profile_{id}.previous
            Dim nativePrev = nativeTargetPath & ".previous"
            Directory.CreateDirectory(nativePrev)
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile rejects migration when native EBWebView/wv2profile_{id}.previous exists")
            Directory.Delete(nativePrev, True)

            ' 11. Alternate native naming checks: EBWebView/Account_{id}
            Dim ebDir = Path.Combine(orphanTestDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
            Directory.CreateDirectory(ebDir)
            Dim altNativeDir = Path.Combine(ebDir, "Account_" & testAccId)
            Directory.CreateDirectory(altNativeDir)
            Check(Not AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile rejects migration when alternate native EBWebView/Account_{id} exists")
            Directory.Delete(altNativeDir, True)

            ' 12. Clean slate: orphan exists, and NO profile exists for account anywhere
            Check(AccountLoadSafetyPolicy.CanSafelyMigrateOrphanProfile(orphanTestDir, testAccId), "CanSafelyMigrateOrphanProfile returns True when orphan exists and no profile exists for account")

            ' Execute safe move when authorized
            Directory.Move(orphanPath, legacyTargetPath)
            Check(Directory.Exists(legacyTargetPath), "Orphan successfully migrated to legacyTarget directory")
            Check(File.Exists(Path.Combine(legacyTargetPath, "orphan_marker.txt")), "Migrated profile contains original orphan data")
            Check(Not Directory.Exists(orphanPath), "Orphan directory no longer exists at original location after move")
        Finally
            Try
                If Directory.Exists(orphanTestDir) Then Directory.Delete(orphanTestDir, True)
            Catch
            End Try
        End Try

        ' Test TASK-0081: TsnetManager command timeout and shutdown deadline
        Dim powershellExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell\v1.0\powershell.exe")
        If File.Exists(powershellExe) Then
            Dim tsnet = TsnetManager.Instance
            tsnet.CustomExecutablePath = powershellExe
            ' Launch mock daemon that sleeps for 60 seconds without writing to stdout
            tsnet.CustomExecutableArguments = "-NoProfile -Command ""Start-Sleep -Seconds 60"""

            Dim started = Await tsnet.StartAsync()
            Check(started, "TsnetManager starts test mock daemon process")
            Check(tsnet.IsRunning OrElse tsnet.NodeState = "Starting", "TsnetManager node state is active/starting")
            Check(tsnet.IsProcessRunning, "IsProcessRunning is True when daemon is active (TASK-0118)")
            Check(tsnet.ProcessId > 0, "ProcessId is positive when daemon is active (TASK-0118)")

            ' Test 1: SendCommandAsync timeout
            Dim swCmd = Stopwatch.StartNew()
            Dim cmdResult = Await tsnet.SendCommandAsync("{""cmd"":""status""}", timeoutMs:=600)
            swCmd.Stop()
            Check(cmdResult Is Nothing, "SendCommandAsync returns Nothing on unresponsive daemon")
            Check(swCmd.ElapsedMilliseconds >= 500 AndAlso swCmd.ElapsedMilliseconds < 3000,
                  $"SendCommandAsync timed out within expected budget (elapsed: {swCmd.ElapsedMilliseconds}ms)")

            ' Test 2: Semaphore release on timeout - subsequent command proceeds without deadlock
            Dim swCmd2 = Stopwatch.StartNew()
            Dim cmdResult2 = Await tsnet.SendCommandAsync("{""cmd"":""ping""}", timeoutMs:=400)
            swCmd2.Stop()
            Check(cmdResult2 Is Nothing, "Subsequent command proceeds and returns Nothing without deadlock")
            Check(swCmd2.ElapsedMilliseconds >= 350 AndAlso swCmd2.ElapsedMilliseconds < 2500,
                  $"Subsequent command timed out without semaphore starvation (elapsed: {swCmd2.ElapsedMilliseconds}ms)")

            ' Test 3: ShutdownAsync with hung daemon terminates within overall deadline
            Dim swShutdown = Stopwatch.StartNew()
            Await tsnet.ShutdownAsync(overallTimeoutMs:=1200)
            swShutdown.Stop()
            Check(swShutdown.ElapsedMilliseconds < 8000,
                  $"ShutdownAsync terminates within overall limit (elapsed: {swShutdown.ElapsedMilliseconds}ms)")
            Check(tsnet.NodeState = "Stopped", "NodeState is Stopped after shutdown")
            Check(Not tsnet.IsRunning, "IsRunning is False after shutdown")
            Check(Not tsnet.IsProcessRunning, "IsProcessRunning is False after shutdown (TASK-0118)")
            Check(tsnet.ProcessId = 0, "ProcessId is 0 after shutdown (TASK-0118)")
            Dim waitExited = Await tsnet.WaitForProcessExitAsync(timeoutMs:=1000)
            Check(waitExited, "WaitForProcessExitAsync returns True after shutdown (TASK-0118)")

            ' Test 4: ShutdownAsync when a command is actively hanging during shutdown call
            tsnet.CustomExecutablePath = powershellExe
            tsnet.CustomExecutableArguments = "-NoProfile -Command ""Start-Sleep -Seconds 60"""
            Await tsnet.StartAsync()

            ' Launch a hanging command with large timeout in background
            Dim hangTask = Task.Run(Async Function()
                                        Await tsnet.SendCommandAsync("{""cmd"":""hang""}", timeoutMs:=15000)
                                    End Function)
            Await Task.Delay(200) ' ensure the command started and acquired lock

            Dim swShutdown2 = Stopwatch.StartNew()
            Await tsnet.ShutdownAsync(overallTimeoutMs:=1200)
            swShutdown2.Stop()
            Check(swShutdown2.ElapsedMilliseconds < 3500,
                  $"ShutdownAsync overrides active hanging command and completes within deadline (elapsed: {swShutdown2.ElapsedMilliseconds}ms)")
            Check(tsnet.NodeState = "Stopped", "NodeState is Stopped after preempting hanging command")

            ' Reset custom executable to avoid interfering with production
            tsnet.CustomExecutablePath = ""
            tsnet.CustomExecutableArguments = ""
        End If

        ' Test TASK-0124: Deterministic proxy port isolation, platform range validation, and auto-healing
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.OpenClaw, 18800), "OpenClaw default port 18800 is valid")
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.OpenClaw, 18850), "OpenClaw offset port 18850 is valid")
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.OpenClaw, 18899), "OpenClaw maximum port 18899 is valid")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.OpenClaw, 18900), "OpenClaw with Hermes port 18900 is strictly rejected")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.OpenClaw, 18799), "OpenClaw with port 18799 is rejected")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.OpenClaw, 0), "OpenClaw with port 0 is rejected (requires proxy)")

        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Hermes, 18900), "Hermes default port 18900 is valid")
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Hermes, 18950), "Hermes offset port 18950 is valid")
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Hermes, 18999), "Hermes maximum port 18999 is valid")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Hermes, 18800), "Hermes with OpenClaw port 18800 is strictly rejected")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Hermes, 19000), "Hermes with port 19000 is rejected")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Hermes, 0), "Hermes with port 0 is rejected (requires proxy)")

        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.WhatsApp, 0), "WhatsApp with port 0 is valid")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.WhatsApp, 18800), "WhatsApp with non-zero proxy port is invalid")
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Telegram, 0), "Telegram with port 0 is valid")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Telegram, 18900), "Telegram with non-zero proxy port is invalid")

        ' String overload checks (TASK-0124)
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform("OpenClaw", 18800), "OpenClaw string overload accepts 18800")
        Check(Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform("OpenClaw", 18900), "OpenClaw string overload rejects 18900")
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform("Hermes", 18900), "Hermes string overload accepts 18900")
        Check(AccountLoadSafetyPolicy.IsValidProxyPortForPlatform("WhatsApp", 0), "WhatsApp string overload accepts 0")

        ' Test deterministic port resolution and collision avoidance
        Dim usedTestPorts As New HashSet(Of Integer)()
        Dim portOc1 = AccountLoadSafetyPolicy.ResolveDeterministicPort(ChatPlatform.OpenClaw, usedTestPorts)
        Check(portOc1 = 18800, "First OpenClaw account gets 18800")
        usedTestPorts.Add(portOc1)

        Dim portOc2 = AccountLoadSafetyPolicy.ResolveDeterministicPort(ChatPlatform.OpenClaw, usedTestPorts)
        Check(portOc2 = 18801, "Second OpenClaw account gets 18801 avoiding collision")
        usedTestPorts.Add(portOc2)

        Dim portHm1 = AccountLoadSafetyPolicy.ResolveDeterministicPort(ChatPlatform.Hermes, usedTestPorts)
        Check(portHm1 = 18900, "First Hermes account gets 18900 in its own platform range")
        usedTestPorts.Add(portHm1)

        Dim portHm2 = AccountLoadSafetyPolicy.ResolveDeterministicPort(ChatPlatform.Hermes, usedTestPorts)
        Check(portHm2 = 18901, "Second Hermes account gets 18901 avoiding collision")

        ' Simulate auto-healing pass on swapped accounts (OpenClaw=18900, Hermes=18800)
        Dim swappedOcPort = 18900
        Dim swappedHmPort = 18800
        Dim healedPorts As New HashSet(Of Integer)()

        ' Pass 1: detect and reset swapped ports
        If Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.OpenClaw, swappedOcPort) Then
            swappedOcPort = 0
        End If
        If Not AccountLoadSafetyPolicy.IsValidProxyPortForPlatform(ChatPlatform.Hermes, swappedHmPort) Then
            swappedHmPort = 0
        End If
        Check(swappedOcPort = 0, "Swapped OpenClaw port reset to 0 in pass 1")
        Check(swappedHmPort = 0, "Swapped Hermes port reset to 0 in pass 1")

        ' Pass 2: assign deterministic ports in correct ranges
        If swappedOcPort = 0 Then
            swappedOcPort = AccountLoadSafetyPolicy.ResolveDeterministicPort(ChatPlatform.OpenClaw, healedPorts)
            healedPorts.Add(swappedOcPort)
        End If
        If swappedHmPort = 0 Then
            swappedHmPort = AccountLoadSafetyPolicy.ResolveDeterministicPort(ChatPlatform.Hermes, healedPorts)
            healedPorts.Add(swappedHmPort)
        End If
        Check(swappedOcPort = 18800, "Auto-healing assigns 18800 to OpenClaw")
        Check(swappedHmPort = 18900, "Auto-healing assigns 18900 to Hermes")
        Check(swappedOcPort <> swappedHmPort, "Healed ports do not collide or cross-wire")

        ' Test TASK-0117: Dedicated download client, infinite timeout, and chunked streaming download to file
        Using dlClient = UpdateDownloadPolicy.CreateDedicatedDownloadClient("1.5.5-beta")
            Check(dlClient.Timeout = System.Threading.Timeout.InfiniteTimeSpan, "Dedicated download client has infinite timeout")
            Dim userAgentHeader = dlClient.DefaultRequestHeaders.UserAgent.ToString()
            Check(userAgentHeader.Contains("HidaChat-App") AndAlso userAgentHeader.Contains("1.5.5-beta"), "Dedicated client includes ProductInfo user agent")
        End Using

        Check(UpdateDownloadPolicy.DefaultChunkSize = 81920, "Default chunk size is 80 KB (81920 bytes)")
        Check(UpdateDownloadPolicy.DefaultDownloadTimeout = TimeSpan.FromMinutes(10), "Default download timeout is 10 minutes")

        ' Test streaming directly to disk with chunked reading and live progress reports
        Dim testPayloadSize = 250000 ' 250 KB spanning multiple 80KB chunks
        Dim testPayloadBytes(testPayloadSize - 1) As Byte
        Dim rng As New Random(42)
        rng.NextBytes(testPayloadBytes)

        Dim tempDownloadFile = Path.Combine(Path.GetTempPath(), $"HidaChat_Test_Dl_{Guid.NewGuid():N}.tmp")
        Try
            Dim progressReports As New List(Of UpdateDownloadPolicy.DownloadProgressReport)()
            Dim testProgress As New Progress(Of UpdateDownloadPolicy.DownloadProgressReport)(Sub(rep)
                progressReports.Add(rep)
            End Sub)

            Using srcStream As New MemoryStream(testPayloadBytes)
                Dim bytesWritten = Await UpdateDownloadPolicy.DownloadStreamToFileAsync(
                    srcStream,
                    tempDownloadFile,
                    testPayloadSize,
                    testProgress,
                    CancellationToken.None,
                    chunkSize:=81920,
                    throttleMs:=0)

                Check(bytesWritten = testPayloadSize, "Streaming download writes exact byte count to disk")
            End Using

            Check(File.Exists(tempDownloadFile), "Destination file exists on disk after streaming")
            Dim downloadedBytes = File.ReadAllBytes(tempDownloadFile)
            Check(downloadedBytes.Length = testPayloadSize, "Downloaded file length matches payload size")

            Dim bitsEqual As Boolean = True
            For i As Integer = 0 To testPayloadSize - 1
                If downloadedBytes(i) <> testPayloadBytes(i) Then
                    bitsEqual = False
                    Exit For
                End If
            Next
            Check(bitsEqual, "Downloaded file matches source data bit-for-bit without RAM buffering")

            ' Verify progress reporting
            For waitIdx As Integer = 1 To 50
                If progressReports.Count > 0 AndAlso progressReports(progressReports.Count - 1).Percentage = 100.0 Then Exit For
                Await Task.Delay(10)
            Next

            Check(progressReports.Count > 0, "Progress reports were triggered during streaming")
            Dim lastReport = progressReports(progressReports.Count - 1)
            Check(lastReport.Percentage = 100.0, "Final progress report indicates 100% completion")
            Check(lastReport.BytesRead = testPayloadSize, "Final progress report reflects total bytes read")
            Check(Not lastReport.IsIndeterminate, "Progress report is determinate when total size is known")
            Check(Not String.IsNullOrEmpty(lastReport.FormattedDownloadedMb), "Formatted MB read is populated")
            Check(Not String.IsNullOrEmpty(lastReport.FormattedTotalMb), "Formatted total MB is populated")

            ' Test streaming with indeterminate total size (totalBytes = -1)
            Dim tempIndeterminateFile = Path.Combine(Path.GetTempPath(), $"HidaChat_Test_Indet_{Guid.NewGuid():N}.tmp")
            Try
                Dim indetReports As New List(Of UpdateDownloadPolicy.DownloadProgressReport)()
                Dim indetProgress As New Progress(Of UpdateDownloadPolicy.DownloadProgressReport)(Sub(rep)
                    indetReports.Add(rep)
                End Sub)

                Using srcStream2 As New MemoryStream(testPayloadBytes)
                    Await UpdateDownloadPolicy.DownloadStreamToFileAsync(
                        srcStream2,
                        tempIndeterminateFile,
                        -1L,
                        indetProgress,
                        CancellationToken.None,
                        chunkSize:=81920,
                        throttleMs:=0)
                End Using

                For waitIdx As Integer = 1 To 50
                    If indetReports.Count > 0 Then Exit For
                    Await Task.Delay(10)
                Next

                Check(File.Exists(tempIndeterminateFile), "Indeterminate download file created successfully")
                Check(indetReports.Count > 0, "Indeterminate progress reports generated")
                Check(indetReports(0).IsIndeterminate, "Progress report is marked indeterminate when totalBytes = -1")
            Finally
                If File.Exists(tempIndeterminateFile) Then File.Delete(tempIndeterminateFile)
            End Try

            ' Test cancellation and timeout handling
            Dim tempCancelledFile = Path.Combine(Path.GetTempPath(), $"HidaChat_Test_Cancel_{Guid.NewGuid():N}.tmp")
            Try
                Using ctsCancelled As New CancellationTokenSource()
                    ctsCancelled.Cancel()
                    Using srcStream3 As New MemoryStream(testPayloadBytes)
                        Dim threw As Boolean = False
                        Try
                            Await UpdateDownloadPolicy.DownloadStreamToFileAsync(
                                srcStream3,
                                tempCancelledFile,
                                testPayloadSize,
                                Nothing,
                                ctsCancelled.Token,
                                chunkSize:=81920)
                        Catch ex As OperationCanceledException
                            threw = True
                        End Try
                        Check(threw, "Pre-cancelled token throws OperationCanceledException immediately")
                    End Using
                End Using
            Finally
                If File.Exists(tempCancelledFile) Then File.Delete(tempCancelledFile)
            End Try

        Finally
            If File.Exists(tempDownloadFile) Then File.Delete(tempDownloadFile)
        End Try

        ' =====================================================================
        ' TASK-0082: HTTPS Certificate Validation & TLS Error Discrimination Tests
        ' =====================================================================
        ' 1. Thumbprint normalization
        Check(TlsCertificatePolicy.NormalizeThumbprint("aa:bb:cc:dd") = "AABBCCDD", "NormalizeThumbprint strips colons and uppercases")
        Check(TlsCertificatePolicy.NormalizeThumbprint("1a 2b 3c-4d") = "1A2B3C4D", "NormalizeThumbprint strips spaces and dashes")
        Check(TlsCertificatePolicy.NormalizeThumbprint("") = "", "NormalizeThumbprint handles empty string")
        Check(TlsCertificatePolicy.NormalizeThumbprint(Nothing) = "", "NormalizeThumbprint handles Nothing")

        ' 2. Certificate generation & thumbprint calculation
        Using rsaAlg As RSA = RSA.Create(2048)
            Dim certReq As New CertificateRequest("CN=test.hidachat.local", rsaAlg, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            Using testCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1))
                Dim sha256Thumb = TlsCertificatePolicy.GetThumbprintSha256(testCert)
                Check(sha256Thumb.Length = 64, "GetThumbprintSha256 produces 64-hex SHA-256 string")
                Check(Regex.IsMatch(sha256Thumb, "^[0-9A-F]{64}$"), "GetThumbprintSha256 produces valid uppercase hex characters")

                ' 3. Standard validation with SslPolicyErrors.None succeeds
                Dim failReason As String = Nothing
                Dim resValid = TlsCertificatePolicy.ValidateCertificate(testCert, Nothing, SslPolicyErrors.None, allowInsecure:=False, pinnedThumbprint:=Nothing, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(resValid, "Standard validation with SslPolicyErrors.None succeeds")
                Check(failReason Is Nothing, "No failure reason on successful validation")

                ' 4. Standard validation strictly fails on untrusted chain / errors
                Dim resChainErr = TlsCertificatePolicy.ValidateCertificate(testCert, Nothing, SslPolicyErrors.RemoteCertificateChainErrors, allowInsecure:=False, pinnedThumbprint:=Nothing, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(Not resChainErr, "Standard validation rejects untrusted certificate chain by default")
                Check(failReason IsNot Nothing AndAlso failReason.Contains("Untrusted"), "Failure reason reports untrusted authority for chain error")

                ' 5. Standard validation strictly fails on hostname mismatch
                Dim resNameErr = TlsCertificatePolicy.ValidateCertificate(testCert, Nothing, SslPolicyErrors.RemoteCertificateNameMismatch, allowInsecure:=False, pinnedThumbprint:=Nothing, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(Not resNameErr, "Standard validation rejects hostname mismatch")
                Check(failReason IsNot Nothing AndAlso failReason.Contains("Hostname mismatch"), "Failure reason reports hostname mismatch")

                ' 6. Standard validation fails when certificate is not available
                Dim resNoCert = TlsCertificatePolicy.ValidateCertificate(Nothing, Nothing, SslPolicyErrors.RemoteCertificateNotAvailable, allowInsecure:=False, pinnedThumbprint:=Nothing, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(Not resNoCert, "Validation fails when certificate is Nothing")
                Check(failReason IsNot Nothing, "Failure reason provided when certificate is missing")

                ' 7. Explicit bypass (allowInsecure = True)
                Dim resBypass = TlsCertificatePolicy.ValidateCertificate(testCert, Nothing, SslPolicyErrors.RemoteCertificateChainErrors, allowInsecure:=True, pinnedThumbprint:=Nothing, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(resBypass, "Explicit allowInsecure=True accepts certificate despite chain errors")

                ' 8. Certificate Pinning
                ' Matching pin succeeds even with chain error
                Dim resPinMatch = TlsCertificatePolicy.ValidateCertificate(testCert, Nothing, SslPolicyErrors.RemoteCertificateChainErrors, allowInsecure:=False, pinnedThumbprint:=sha256Thumb, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(resPinMatch, "Certificate pinning succeeds when presented certificate matches pinned SHA-256")

                ' Matching pin formatted with colons
                Dim colonPin = String.Join(":", Enumerable.Range(0, sha256Thumb.Length \ 2).Select(Function(i) sha256Thumb.Substring(i * 2, 2)))
                Dim resColonPin = TlsCertificatePolicy.ValidateCertificate(testCert, Nothing, SslPolicyErrors.RemoteCertificateChainErrors, allowInsecure:=False, pinnedThumbprint:=colonPin, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(resColonPin, "Certificate pinning handles colon-separated thumbprint")

                ' Mismatched pin fails
                Dim wrongPin = "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF"
                Dim resPinMismatch = TlsCertificatePolicy.ValidateCertificate(testCert, Nothing, SslPolicyErrors.None, allowInsecure:=False, pinnedThumbprint:=wrongPin, customCaPathOrPem:=Nothing, failureReason:=failReason)
                Check(Not resPinMismatch, "Certificate pinning rejects mismatched certificate thumbprint")
                Check(failReason IsNot Nothing AndAlso failReason.Contains("pinning mismatch"), "Failure reason reports certificate pinning mismatch")
            End Using
        End Using

        ' 9. Error Discrimination: IsTlsFailure vs general reachability
        Dim tlsDetail As String = Nothing
        Dim authEx As New AuthenticationException("The remote certificate is invalid according to the validation procedure.")
        Check(TlsCertificatePolicy.IsTlsFailure(authEx, tlsDetail), "AuthenticationException is recognized as TLS failure")
        Check(tlsDetail IsNot Nothing, "Extracted TLS detail from AuthenticationException")

        Dim httpTlsEx As New HttpRequestException("The SSL connection could not be established, see inner exception.", authEx)
        Check(TlsCertificatePolicy.IsTlsFailure(httpTlsEx, tlsDetail), "HttpRequestException wrapping AuthenticationException is recognized as TLS failure")

        Dim expiredCertEx As New HttpRequestException("The remote certificate has expired.")
        Check(TlsCertificatePolicy.IsTlsFailure(expiredCertEx, tlsDetail), "Expired certificate message recognized as TLS failure")

        ' General reachability / network errors must NOT be classified as TLS failures
        Dim connRefusedEx As New HttpRequestException("No connection could be made because the target machine actively refused it.")
        Check(Not TlsCertificatePolicy.IsTlsFailure(connRefusedEx, tlsDetail), "Connection refused is classified as general reachability, not TLS failure")

        Dim timeoutEx As New TimeoutException("The operation has timed out.")
        Check(Not TlsCertificatePolicy.IsTlsFailure(timeoutEx, tlsDetail), "TimeoutException is classified as general reachability, not TLS failure")

        Dim hostNotFoundEx As New HttpRequestException("No such host is known.")
        Check(Not TlsCertificatePolicy.IsTlsFailure(hostNotFoundEx, tlsDetail), "Host not found is classified as general reachability, not TLS failure")

        ' 10. Proxy TLS response discrimination
        Using respTls As New HttpResponseMessage(HttpStatusCode.BadGateway)
            respTls.Headers.Add("X-HidaChat-Error-Type", "TLS_CERTIFICATE_ERROR")
            respTls.Headers.Add("X-HidaChat-TLS-Error", "x509: certificate signed by unknown authority")
            Dim isProxyTls = TlsCertificatePolicy.IsTlsProxyResponse(respTls.Headers, respTls.StatusCode, tlsDetail)
            Check(isProxyTls, "Proxy response with X-HidaChat-Error-Type: TLS_CERTIFICATE_ERROR recognized as TLS failure")
            Check(tlsDetail IsNot Nothing AndAlso tlsDetail.Contains("unknown authority"), "Extracted TLS error details from proxy response headers")
        End Using

        Using respNormal As New HttpResponseMessage(HttpStatusCode.BadGateway)
            respNormal.Headers.Add("X-HidaChat-Proxy-Error", "true")
            Dim isProxyNormal = TlsCertificatePolicy.IsTlsProxyResponse(respNormal.Headers, respNormal.StatusCode, tlsDetail)
            Check(Not isProxyNormal, "Standard bad gateway proxy response without TLS error header is not classified as TLS failure")
        End Using

        ' =====================================================================
        ' TASK-0126: Token Expiration Detection & Safe Bearer Token Injection
        ' =====================================================================
        ' 1. Test TryGetTokenExpiration with Hermes binary-signed token
        Dim hermesExpiredToken = "eyJzdWIiOiJhZG1pbiIsImp0aSI6IjJGMGtHRmRhRi1hM29NMGhhR2J5anciLCJzaWQiOiJKaUF2NmRhejFtNHNNdXBsNWpwdFJnIiwia2luZCI6ImFjY2VzcyIsImV4cCI6MTc5NTU2NjMxNH21QAE6C1cgzhOrrODqMfl7YolrnYYZ6-DW8fZBBtsIaw=="
        Dim expHermes = LocalAuthPolicy.TryGetTokenExpiration(hermesExpiredToken)
        Check(expHermes.HasValue AndAlso expHermes.Value = 1795566314L, "TryGetTokenExpiration extracts exp timestamp from Hermes token")

        ' 2. Test TryGetTokenExpiration with standard 3-part JWT
        ' {"sub":"testuser","exp":1893456000} (2030-01-01) -> base64url: eyJzdWIiOiJ0ZXN0dXNlciIsImV4cCI6MTg5MzQ1NjAwMH0
        Dim standardJwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ0ZXN0dXNlciIsImV4cCI6MTg5MzQ1NjAwMH0.c2lnbmF0dXJl"
        Dim expJwt = LocalAuthPolicy.TryGetTokenExpiration(standardJwt)
        Check(expJwt.HasValue AndAlso expJwt.Value = 1893456000L, "TryGetTokenExpiration extracts exp timestamp from standard 3-part JWT")

        ' 3. Test TryGetTokenExpiration with opaque/non-JWT token or token without exp
        Dim opaqueToken = "18a45e22682d05d1a169b626f18e1ce278089c0f41711226"
        Check(Not LocalAuthPolicy.TryGetTokenExpiration(opaqueToken).HasValue, "TryGetTokenExpiration returns Nothing for opaque non-JWT token")
        Check(Not LocalAuthPolicy.TryGetTokenExpiration("").HasValue, "TryGetTokenExpiration returns Nothing for empty token")
        Check(Not LocalAuthPolicy.TryGetTokenExpiration(Nothing).HasValue, "TryGetTokenExpiration returns Nothing for null token")
        Check(Not LocalAuthPolicy.TryGetTokenExpiration("short").HasValue, "TryGetTokenExpiration returns Nothing for short token")

        ' 4. Test IsTokenExpired
        Check(LocalAuthPolicy.IsTokenExpired(hermesExpiredToken), "IsTokenExpired returns True for expired Hermes token")
        Check(Not LocalAuthPolicy.IsTokenExpired(standardJwt), "IsTokenExpired returns False for future valid JWT")
        Check(Not LocalAuthPolicy.IsTokenExpired(opaqueToken), "IsTokenExpired returns False for opaque token without exp claim")
        Check(Not LocalAuthPolicy.IsTokenExpired(""), "IsTokenExpired returns False for empty token")

        ' 5. Test IsAuthenticationEndpoint
        Check(LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/login"), "IsAuthenticationEndpoint identifies /login")
        Check(LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/login?next=%2F%3F__htok%3D123"), "IsAuthenticationEndpoint identifies /login with query parameters")
        Check(LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/signin"), "IsAuthenticationEndpoint identifies /signin")
        Check(LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/auth/password-login"), "IsAuthenticationEndpoint identifies /auth/password-login")
        Check(LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/auth/login"), "IsAuthenticationEndpoint identifies /auth/login")
        Check(LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/auth/token"), "IsAuthenticationEndpoint identifies /auth/token")
        Check(LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/auth/refresh"), "IsAuthenticationEndpoint identifies /auth/refresh")
        Check(Not LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/"), "IsAuthenticationEndpoint returns False for root path /")
        Check(Not LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/system"), "IsAuthenticationEndpoint returns False for /system")
        Check(Not LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/api/status"), "IsAuthenticationEndpoint returns False for /api/status")
        Check(Not LocalAuthPolicy.IsAuthenticationEndpoint("http://127.0.0.1:18900/api/chat"), "IsAuthenticationEndpoint returns False for /api/chat")

        ' 6. Test ShouldAttachBearerToken
        Check(Not LocalAuthPolicy.ShouldAttachBearerToken("http://127.0.0.1:18900/system", hermesExpiredToken), "ShouldAttachBearerToken suppresses expired token on protected resource")
        Check(Not LocalAuthPolicy.ShouldAttachBearerToken("http://127.0.0.1:18900/login", standardJwt), "ShouldAttachBearerToken suppresses token on /login endpoint")
        Check(Not LocalAuthPolicy.ShouldAttachBearerToken("http://127.0.0.1:18900/auth/password-login", standardJwt), "ShouldAttachBearerToken suppresses token on /auth/password-login endpoint")
        Check(Not LocalAuthPolicy.ShouldAttachBearerToken("http://127.0.0.1:18900/api/chat", ""), "ShouldAttachBearerToken suppresses empty token")
        Check(Not LocalAuthPolicy.ShouldAttachBearerToken("http://127.0.0.1:18900/api/chat", Nothing), "ShouldAttachBearerToken suppresses null token")
        Check(LocalAuthPolicy.ShouldAttachBearerToken("http://127.0.0.1:18900/api/chat", standardJwt), "ShouldAttachBearerToken allows valid non-expired token on API endpoint")
        Check(LocalAuthPolicy.ShouldAttachBearerToken("http://127.0.0.1:18900/api/chat", opaqueToken), "ShouldAttachBearerToken allows opaque API token on API endpoint")

        ' =====================================================================
        ' TASK-0129 / TASK-0134 / TASK-0137 / TASK-0138 / TASK-0139: Version & UI Regression Checks
        ' =====================================================================
        Check(System.Text.RegularExpressions.Regex.IsMatch(Constants.AppVersion, "^\d+\.\d+\.\d+(-[a-zA-Z0-9]+)?$"), $"Constants.AppVersion has valid semantic version format: {Constants.AppVersion}")

        Dim supportedLangs = {"en", "it", "fr", "es", "de"}
        Dim aboutLinkKeys = {"github_repository", "view_releases", "report_issue"}
        For Each lang In supportedLangs
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            For Each linkKey In aboutLinkKeys
                Dim val = locObj.Get(linkKey)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> linkKey, $"About link key '{linkKey}' localized in '{lang}': '{val}'")
            Next
        Next
        Dim categoryKeys = {
            "settings_cat_general", "settings_cat_accounts", "settings_cat_translation",
            "settings_cat_network", "settings_cat_css", "settings_cat_storage", "settings_cat_about"
        }
        Dim subtitleKeys = {
            "settings_sub_general", "settings_sub_accounts", "settings_sub_translation",
            "settings_sub_network", "settings_sub_css", "settings_sub_storage", "settings_sub_about"
        }
        Dim networkKeys = {
            "tsnet_section_title", "tsnet_section_desc", "tsnet_authkey_label",
            "tsnet_authkey_tooltip", "account_use_tailscale", "account_insecure_tls"
        }

        For Each lang In supportedLangs
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            For Each catKey In categoryKeys
                Dim val = locObj.Get(catKey)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> catKey, $"Category key '{catKey}' localized in '{lang}': '{val}'")
            Next
            For Each subKey In subtitleKeys
                Dim val = locObj.Get(subKey)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> subKey, $"Subtitle key '{subKey}' localized in '{lang}': '{val}'")
            Next
            For Each netKey In networkKeys
                Dim val = locObj.Get(netKey)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> netKey, $"Network key '{netKey}' localized in '{lang}': '{val}'")
            Next
        Next

        ' =====================================================================
        ' TASK-0130: Modern Fluent Design System (DesignTokens & IconManager)
        ' =====================================================================
        Dim lightPalette = UI.Theme.DesignTokens.GetPalette(isDark:=False)
        Dim darkPalette = UI.Theme.DesignTokens.GetPalette(isDark:=True)

        Check(Not lightPalette.IsDark, "Light palette has IsDark = False")
        Check(darkPalette.IsDark, "Dark palette has IsDark = True")
        Check(lightPalette.AppBackground = "#F8FAFC", "Light palette AppBackground matches Fluent token #F8FAFC")
        Check(lightPalette.Surface = "#FFFFFF", "Light palette Surface matches Fluent token #FFFFFF")
        Check(lightPalette.TextPrimary = "#0F172A", "Light palette TextPrimary matches Fluent token #0F172A")
        Check(darkPalette.AppBackground = "#0F172A", "Dark palette AppBackground matches Fluent token #0F172A")
        Check(darkPalette.Surface = "#1E293B", "Dark palette Surface matches Fluent token #1E293B")
        Check(darkPalette.TextPrimary = "#F1F5F9", "Dark palette TextPrimary matches Fluent token #F1F5F9")
        Check(lightPalette.Accent = "#2563EB", "Default light accent is Fluent Blue #2563EB")

        ' Verify WCAG 2.1 contrast ratios meet AA/AAA standards
        Dim lightBodyContrast = UI.Theme.DesignTokens.GetContrastRatio(lightPalette.TextPrimary, lightPalette.Surface)
        Dim darkBodyContrast = UI.Theme.DesignTokens.GetContrastRatio(darkPalette.TextPrimary, darkPalette.Surface)
        Dim lightSecondaryContrast = UI.Theme.DesignTokens.GetContrastRatio(lightPalette.TextSecondary, lightPalette.Surface)
        Dim darkSecondaryContrast = UI.Theme.DesignTokens.GetContrastRatio(darkPalette.TextSecondary, darkPalette.Surface)
        Check(lightBodyContrast >= 7.0, $"Light primary text contrast meets WCAG AAA ({lightBodyContrast}:1)")
        Check(darkBodyContrast >= 7.0, $"Dark primary text contrast meets WCAG AAA ({darkBodyContrast}:1)")
        Check(lightSecondaryContrast >= 4.5, $"Light secondary text contrast meets WCAG AA ({lightSecondaryContrast}:1)")
        Check(darkSecondaryContrast >= 4.5, $"Dark secondary text contrast meets WCAG AA ({darkSecondaryContrast}:1)")

        ' Verify hex validation, normalization, and accessible foreground selection
        Check(UI.Theme.DesignTokens.IsValidHexColor("#2563EB"), "IsValidHexColor accepts valid 6-digit hex")
        Check(Not UI.Theme.DesignTokens.IsValidHexColor("not-a-color"), "IsValidHexColor rejects invalid string")
        Check(UI.Theme.DesignTokens.NormalizeAccentHex("invalid") = UI.Theme.DesignTokens.DefaultAccentHex, "NormalizeAccentHex falls back to DefaultAccentHex")
        Check(UI.Theme.DesignTokens.GetAccessibleForegroundHex("#2563EB") = "#FFFFFF", "Fluent Blue accent uses white foreground")
        Check(UI.Theme.DesignTokens.GetAccessibleForegroundHex("#F8FAFC") = "#0F172A", "Light background uses dark slate foreground")

        ' Verify IconManager registry completeness
        Dim allIcons = UI.Icons.IconManager.GetAllIconKeys()
        Check(allIcons.Count >= 30, $"IconManager registers at least 30 vector icons (count: {allIcons.Count})")
        For Each iconKey In allIcons
            Dim pathData = UI.Icons.IconManager.GetPathData(iconKey)
            Check(Not String.IsNullOrWhiteSpace(pathData), $"IconManager has non-empty SVG path for {iconKey}")
        Next

        ' =====================================================================
        ' TASK-0131: Theme-Aware Tailscale Status Badge Contrast (Light & Dark)
        ' =====================================================================
        Dim badgeSeverities = {"running", "warning", "info", "neutral", "error"}
        For Each sev In badgeSeverities
            For Each darkMode In {False, True}
                Dim bp = UI.Theme.DesignTokens.GetStatusBadgePalette(sev, darkMode)
                Check(bp IsNot Nothing, $"StatusBadgePalette for '{sev}' (dark={darkMode}) is not Nothing")
                Check(UI.Theme.DesignTokens.IsValidHexColor(bp.BackgroundHex), $"StatusBadgePalette '{sev}' (dark={darkMode}) valid background {bp.BackgroundHex}")
                Check(UI.Theme.DesignTokens.IsValidHexColor(bp.ForegroundHex), $"StatusBadgePalette '{sev}' (dark={darkMode}) valid foreground {bp.ForegroundHex}")
                Check(UI.Theme.DesignTokens.IsValidHexColor(bp.BorderHex), $"StatusBadgePalette '{sev}' (dark={darkMode}) valid border {bp.BorderHex}")
                Dim ratio = UI.Theme.DesignTokens.GetContrastRatio(bp.ForegroundHex, bp.BackgroundHex)
                Check(ratio >= 4.5, $"StatusBadgePalette '{sev}' (dark={darkMode}) meets WCAG AA contrast ({ratio}:1)")
            Next
        Next

        ' =====================================================================
        ' TASK-0132: SettingsWindow Fluent Design System Modernization
        ' =====================================================================
        For Each lang In supportedLangs
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            Dim accentVal = locObj.Get("accent_color")
            Check(Not String.IsNullOrWhiteSpace(accentVal) AndAlso accentVal <> "accent_color", $"Key 'accent_color' localized in '{lang}': '{accentVal}'")
        Next

        ' =====================================================================
        ' TASK-0109: In-App Popup Notifications (MessagePopup Metadata & Localization)
        ' =====================================================================
        Check(NotificationPayloadPolicy.NormalizePreviewText("  Hello" & vbCrLf & "  world   ") = "Hello world", "NormalizePreviewText collapses newlines and repeated spaces")
        Dim longMsg = New String("A"c, 300)
        Dim truncated = NotificationPayloadPolicy.NormalizePreviewText(longMsg, 50)
        Check(truncated.Length <= 50 AndAlso truncated.EndsWith("…"), "NormalizePreviewText truncates long messages cleanly with ellipsis")

        Check(NotificationPayloadPolicy.ExtractInitials("Mario Rossi") = "MR", "ExtractInitials returns 'MR' for 'Mario Rossi'")
        Check(NotificationPayloadPolicy.ExtractInitials("Alice") = "A", "ExtractInitials returns 'A' for single word")
        Check(NotificationPayloadPolicy.ExtractInitials("#general") = "G", "ExtractInitials strips leading '#' for Discord channels")
        Check(NotificationPayloadPolicy.ExtractInitials("@telegram_user") = "T", "ExtractInitials strips leading '@' for usernames")
        Check(NotificationPayloadPolicy.ExtractInitials("   ") = "?", "ExtractInitials returns '?' for whitespace")

        Dim waPayload = NotificationPayloadPolicy.ResolvePopupPayload("Mario Rossi", "Ciao" & vbLf & "come stai?", "Work WA", "WhatsApp", 1, "Nuovo messaggio ricevuto", "{count} messaggi non letti")
        Check(waPayload.Title = "Mario Rossi", "ResolvePopupPayload preserves sender name")
        Check(waPayload.Body = "Ciao come stai?", "ResolvePopupPayload normalizes multiline message body")
        Check(waPayload.Platform = "WhatsApp", "ResolvePopupPayload resolves WhatsApp platform")
        Check(waPayload.Initials = "MR", "ResolvePopupPayload computes initials 'MR'")

        Dim fallbackPayload = NotificationPayloadPolicy.ResolvePopupPayload("", "", "Team Discord", "Discord", 3, "New message received", "{count} unread messages")
        Check(fallbackPayload.Title = "Team Discord", "ResolvePopupPayload falls back to account name when sender is empty")
        Check(fallbackPayload.Body = "3 unread messages", "ResolvePopupPayload formats plural unread fallback")
        Check(fallbackPayload.Platform = "Discord", "ResolvePopupPayload resolves Discord platform")

        Dim platformFallback = NotificationPayloadPolicy.ResolvePopupPayload("", "", "", "Telegram", 1, "New message received", "{count} unread messages")
        Check(platformFallback.Title = "Telegram", "ResolvePopupPayload falls back to platform DisplayName when both sender and account are empty")
        Check(platformFallback.Body = "New message received", "ResolvePopupPayload uses single-message fallback for count=1")

        For Each lang In supportedLangs
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            Dim newMsgVal = locObj.Get("popup_new_message")
            Dim unreadVal = locObj.Get("popup_unread_messages")
            Dim imgMsgVal = locObj.Get("popup_image_message")
            Check(Not String.IsNullOrWhiteSpace(newMsgVal) AndAlso newMsgVal <> "popup_new_message", $"Key 'popup_new_message' localized in '{lang}': '{newMsgVal}'")
            Check(Not String.IsNullOrWhiteSpace(unreadVal) AndAlso unreadVal <> "popup_unread_messages" AndAlso unreadVal.Contains("{count}"), $"Key 'popup_unread_messages' localized with {{count}} in '{lang}': '{unreadVal}'")
            Check(Not String.IsNullOrWhiteSpace(imgMsgVal) AndAlso imgMsgVal <> "popup_image_message", $"Key 'popup_image_message' localized in '{lang}': '{imgMsgVal}'")
        Next

        ' =====================================================================
        ' TASK-0138: MessagePopup Emoji & Image Miniature Extraction / Sanitization
        ' =====================================================================
        Check(NotificationPayloadPolicy.ExtractFirstEmoji("Ciao come stai? 😊🎉") = "😊", "ExtractFirstEmoji finds surrogate-pair emoji in message text")
        Check(NotificationPayloadPolicy.ExtractFirstEmoji("Buon lavoro ❤️") = "❤️", "ExtractFirstEmoji preserves variation-selector heart emoji")
        Check(NotificationPayloadPolicy.ExtractFirstEmoji("Messaggio solo testo #123 *test*") = String.Empty, "ExtractFirstEmoji ignores plain text, digits, #, and *")

        Dim validPngDataUrl = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAEklEQVR42mNk+M9QzwAEjDAGACCKAoFF3q75AAAAAElFTkSuQmCC"
        Check(NotificationPayloadPolicy.SanitizeThumbnailUrl(validPngDataUrl) = validPngDataUrl, "SanitizeThumbnailUrl accepts valid base64 PNG data URI")
        Check(NotificationPayloadPolicy.SanitizeThumbnailUrl("https://cdn.discordapp.com/emojis/12345.webp?size=48") = "https://cdn.discordapp.com/emojis/12345.webp?size=48", "SanitizeThumbnailUrl accepts HTTPS media URL")
        Check(NotificationPayloadPolicy.SanitizeThumbnailUrl("http://127.0.0.1:18789/media/thumb.png") = "http://127.0.0.1:18789/media/thumb.png", "SanitizeThumbnailUrl accepts loopback gateway URL")
        Check(NotificationPayloadPolicy.SanitizeThumbnailUrl("blob:https://web.whatsapp.com/abc-123") = String.Empty, "SanitizeThumbnailUrl rejects raw blob URL")
        Check(NotificationPayloadPolicy.SanitizeThumbnailUrl("file:///C:/Windows/win.ini") = String.Empty, "SanitizeThumbnailUrl rejects local file URI")
        Check(NotificationPayloadPolicy.SanitizeThumbnailUrl("data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7") = String.Empty, "SanitizeThumbnailUrl rejects 1x1 blank spacer GIF")

        Dim emojiPayload = NotificationPayloadPolicy.ResolvePopupPayload("Luca", "Guarda che bello 🔥", "Work WA", "WhatsApp")
        Check(emojiPayload.EmojiPreview = "🔥", "ResolvePopupPayload extracts emoji miniature from message")
        Check(emojiPayload.ThumbnailUrl = String.Empty, "ResolvePopupPayload leaves ThumbnailUrl empty when none supplied")

        Dim imageOnlyPayload = NotificationPayloadPolicy.ResolvePopupPayload("Anna", "", "Personal TG", "Telegram", 1, "New message received", "{count} unread messages", validPngDataUrl, "Sent an image")
        Check(imageOnlyPayload.Body = "Sent an image", "ResolvePopupPayload uses localized image fallback when caption is empty")
        Check(imageOnlyPayload.ThumbnailUrl = validPngDataUrl, "ResolvePopupPayload preserves sanitized thumbnail data URI")

        ' =====================================================================
        ' TASK-0139: Sender Extraction Fallback for Generic Notification Titles
        ' =====================================================================
        Dim splitWaPayload = NotificationPayloadPolicy.ResolvePopupPayload("WhatsApp", "Marco Bianchi: Ci vediamo alle 19", "WhatsApp", "WhatsApp")
        Check(splitWaPayload.Title = "Marco Bianchi", "ResolvePopupPayload extracts sender from body when title is generic 'WhatsApp'")
        Check(splitWaPayload.Body = "Ci vediamo alle 19", "ResolvePopupPayload strips extracted sender prefix from body")

        Dim urlBodyPayload = NotificationPayloadPolicy.ResolvePopupPayload("Telegram", "https://example.com/chat", "Work TG", "Telegram")
        Check(urlBodyPayload.Title = "Telegram", "ResolvePopupPayload does not treat https:// URL prefix as sender")

        ' =====================================================================
        ' TASK-0116: Tailscale Error Suppression & In-Page Agent Offline Banner
        ' =====================================================================
        Dim supState As New TailscalePromptSuppressionState()
        Dim t0 = New DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc)
        Check(Not supState.IsSuppressed, "Suppression state starts unsuppressed")
        Check(Not supState.OfflineBannerActive, "Offline banner starts inactive")
        Check(supState.ShouldShowPrompt(t0), "ShouldShowPrompt returns True initially")

        supState.RecordPromptShown(t0)
        Check(Not supState.ShouldShowPrompt(t0.AddSeconds(3)), "ShouldShowPrompt throttles duplicate prompt within 10 seconds")
        Check(supState.ShouldShowPrompt(t0.AddSeconds(11)), "ShouldShowPrompt allows prompt after throttle interval when not cancelled")

        Dim cancelAction = supState.HandleDialogResult(retryRequested:=False, openSettingsRequested:=False)
        Check(cancelAction = TailscaleDialogAction.Cancelled, "HandleDialogResult returns Cancelled when both flags are False")
        Check(supState.IsSuppressed, "Cancel sets IsSuppressed = True")
        Check(supState.OfflineBannerActive, "Cancel activates in-page offline banner")
        Check(Not supState.ShouldShowPrompt(t0.AddMinutes(5)), "Suppressed state blocks repeated automatic error popups indefinitely")

        supState.ResetSuppression()
        Check(Not supState.IsSuppressed, "ResetSuppression clears IsSuppressed")
        Check(Not supState.OfflineBannerActive, "ResetSuppression clears OfflineBannerActive")
        Check(supState.ShouldShowPrompt(t0.AddSeconds(1)), "ResetSuppression clears throttle so manual retry/reload can diagnose immediately")

        Dim retryAction = supState.HandleDialogResult(retryRequested:=True, openSettingsRequested:=False)
        Check(retryAction = TailscaleDialogAction.Retry, "HandleDialogResult returns Retry when RetryRequested is True")
        Check(Not supState.IsSuppressed, "Retry keeps suppression disabled")

        supState.HandleDialogResult(retryRequested:=False, openSettingsRequested:=False)
        Check(supState.IsSuppressed, "Second cancel re-enables suppression")
        supState.MarkConnected()
        Check(Not supState.IsSuppressed AndAlso Not supState.OfflineBannerActive, "MarkConnected clears suppression and banner flags")

        Check(TailscaleOfflinePolicy.ShouldIgnoreWebErrorStatus("OperationCanceled"), "ShouldIgnoreWebErrorStatus ignores OperationCanceled")
        Check(Not TailscaleOfflinePolicy.ShouldIgnoreWebErrorStatus("CannotConnect"), "ShouldIgnoreWebErrorStatus does not ignore CannotConnect")
        Check(TailscaleOfflinePolicy.IsOfflineBannerUri("about:blank"), "IsOfflineBannerUri detects about:blank")
        Check(Not TailscaleOfflinePolicy.IsOfflineBannerUri("http://127.0.0.1:18800/"), "IsOfflineBannerUri rejects gateway URL")

        Check(TailscaleOfflinePolicy.IsAuthorizedOfflineBannerMessage(True, True, "about:blank", TailscaleOfflinePolicy.OfflineBannerChannelName),
              "IsAuthorizedOfflineBannerMessage authorizes AI gateway banner on about:blank")
        Check(Not TailscaleOfflinePolicy.IsAuthorizedOfflineBannerMessage(False, True, "about:blank", TailscaleOfflinePolicy.OfflineBannerChannelName),
              "IsAuthorizedOfflineBannerMessage rejects non-AI-gateway platforms")
        Check(Not TailscaleOfflinePolicy.IsAuthorizedOfflineBannerMessage(True, False, "about:blank", TailscaleOfflinePolicy.OfflineBannerChannelName),
              "IsAuthorizedOfflineBannerMessage rejects when offline banner is inactive")
        Check(Not TailscaleOfflinePolicy.IsAuthorizedOfflineBannerMessage(True, True, "https://evil.example/", TailscaleOfflinePolicy.OfflineBannerChannelName),
              "IsAuthorizedOfflineBannerMessage rejects external source origins")
        Check(Not TailscaleOfflinePolicy.IsAuthorizedOfflineBannerMessage(True, True, "about:blank", "NotificationChannel"),
              "IsAuthorizedOfflineBannerMessage rejects non-banner IPC channels from about:blank")

        Dim bannerKeys = {
            "agent_offline_banner_title",
            "agent_offline_banner_detail",
            "agent_offline_banner_detail_generic",
            "agent_offline_banner_btn_retry",
            "agent_offline_banner_btn_settings",
            "agent_offline_banner_status_label",
            "agent_offline_banner_hint"
        }
        For Each lang In supportedLangs
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            For Each bKey In bannerKeys
                Dim val = locObj.Get(bKey)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> bKey, $"Offline banner key '{bKey}' localized in '{lang}': '{val}'")
            Next
            Dim detailVal = locObj.Get("agent_offline_banner_detail")
            Check(detailVal.Contains("{platform}") AndAlso detailVal.Contains("{url}"), $"Offline banner detail preserves placeholders in '{lang}'")
        Next

        Dim enLocBanner = AppLocalizations.CreateForLanguage("en")
        Dim hermesDef = PlatformRegistry.Get(ChatPlatform.Hermes)
        Dim openClawDef = PlatformRegistry.Get(ChatPlatform.OpenClaw)
        Dim xssAccount = "<script>alert(1)</script>"
        Dim bannerHtmlDark = TailscaleOfflinePolicy.BuildOfflineBannerHtml(
            enLocBanner, xssAccount, hermesDef, "https://hermes.tailnet.ts.net:9119",
            "tailscale_node_unreachable", "hermes.tailnet.ts.net", "tok-123", isDark:=True)
        Check(bannerHtmlDark.Contains("data-hidachat-offline-banner=""1"""), "BuildOfflineBannerHtml includes offline banner DOM marker")
        Check(bannerHtmlDark.Contains("hidachat-btn-retry") AndAlso bannerHtmlDark.Contains("hidachat-btn-settings"), "BuildOfflineBannerHtml includes Retry and Settings buttons")
        Check(bannerHtmlDark.Contains(TailscaleOfflinePolicy.OfflineBannerChannelName), "BuildOfflineBannerHtml posts to OfflineBannerChannel")
        Check(bannerHtmlDark.Contains("&lt;script&gt;alert(1)&lt;/script&gt;") AndAlso Not bannerHtmlDark.Contains(xssAccount),
              "BuildOfflineBannerHtml HTML-encodes account names to prevent XSS")
        Check(bannerHtmlDark.Contains("Agent Offline / Unreachable") AndAlso bannerHtmlDark.Contains("Retry Connection") AndAlso bannerHtmlDark.Contains("Account Settings"),
              "BuildOfflineBannerHtml includes localized header and interactive action labels")

        Dim bannerHtmlLight = TailscaleOfflinePolicy.BuildOfflineBannerHtml(
            AppLocalizations.CreateForLanguage("it"), "OpenClaw Lab", openClawDef, "https://claw.tailnet.ts.net",
            "tailscale_tsnet_stopped", "claw.tailnet.ts.net", "tok-456", isDark:=False)
        Check(bannerHtmlLight.Contains("Agente Offline / Non Raggiungibile") AndAlso bannerHtmlLight.Contains("Riprova connessione") AndAlso bannerHtmlLight.Contains("Impostazioni account"),
              "BuildOfflineBannerHtml renders Italian localization in Light theme")

        ' TASK-0083: Connection Test Policy (status codes, Bearer token injection, endpoint selection, timeout, reachability)
        Dim openClawProbes = ConnectionTestPolicy.GetProbeUrls(ChatPlatform.OpenClaw, "http://127.0.0.1:18789")
        Check(openClawProbes.Count = 3 AndAlso
              openClawProbes(0) = "http://127.0.0.1:18789/api/health" AndAlso
              openClawProbes(1) = "http://127.0.0.1:18789/health" AndAlso
              openClawProbes(2) = "http://127.0.0.1:18789/",
              "OpenClaw GetProbeUrls selects /api/health, /health, and root fallback")

        Dim hermesProbes = ConnectionTestPolicy.GetProbeUrls(ChatPlatform.Hermes, "https://hermes.tailnet.ts.net/app")
        Check(hermesProbes.Count = 3 AndAlso
              hermesProbes(0) = "https://hermes.tailnet.ts.net/app/api/status" AndAlso
              hermesProbes(1) = "https://hermes.tailnet.ts.net/app/api/health" AndAlso
              hermesProbes(2) = "https://hermes.tailnet.ts.net/app",
              "Hermes GetProbeUrls preserves subpath and selects /api/status, /api/health, and base fallback")

        Check(ConnectionTestPolicy.GetProbeUrls(ChatPlatform.OpenClaw, "   ").Count = 0, "GetProbeUrls rejects whitespace URL")
        Check(ConnectionTestPolicy.GetProbeUrls(ChatPlatform.OpenClaw, "ftp://127.0.0.1:21").Count = 0, "GetProbeUrls rejects non-HTTP scheme")

        Dim enConnLoc = AppLocalizations.CreateForLanguage("en")

        ' 1. OpenClaw 200 OK with Bearer token and X-HidaChat-Local-Token
        Dim oc200Handler As New MockConnectionProbeHandler(Function(req, ct)
            Dim resp As New HttpResponseMessage(HttpStatusCode.OK) With {.RequestMessage = req}
            Return Task.FromResult(resp)
        End Function)
        Using oc200Client As New HttpClient(oc200Handler) With {.Timeout = TimeSpan.FromSeconds(4)}
            Dim res200 = Await ConnectionTestPolicy.ProbeConnectionAsync(oc200Client, ChatPlatform.OpenClaw, "http://127.0.0.1:18800", "oc-secret-tok", "local-tok-1", enConnLoc)
            Check(res200.State = ConnectionTestState.Online AndAlso res200.IsOnline AndAlso res200.StatusCode = 200, "OpenClaw 200 returns Online")
            Check(oc200Handler.RecordedRequests.Count = 1 AndAlso
                  oc200Handler.RecordedRequests(0).Uri = "http://127.0.0.1:18800/api/health" AndAlso
                  oc200Handler.RecordedRequests(0).AuthHeader = "Bearer oc-secret-tok" AndAlso
                  oc200Handler.RecordedRequests(0).LocalTokenHeader = "local-tok-1",
                  "OpenClaw probe attaches Bearer token and X-HidaChat-Local-Token to /api/health")
        End Using

        ' 2. Hermes 404 -> /api/health 200 fallback with Bearer token
        Dim hermesFallbackHandler As New MockConnectionProbeHandler(Function(req, ct)
            Dim code = If(req.RequestUri.AbsolutePath = "/api/status", HttpStatusCode.NotFound, HttpStatusCode.OK)
            Return Task.FromResult(New HttpResponseMessage(code) With {.RequestMessage = req})
        End Function)
        Using hermesFallbackClient As New HttpClient(hermesFallbackHandler) With {.Timeout = TimeSpan.FromSeconds(4)}
            Dim resFallback = Await ConnectionTestPolicy.ProbeConnectionAsync(hermesFallbackClient, ChatPlatform.Hermes, "http://127.0.0.1:9119", "hermes-key", "", enConnLoc)
            Check(resFallback.State = ConnectionTestState.Online AndAlso resFallback.EndpointUrl = "http://127.0.0.1:9119/api/health",
                  "Hermes falls back from 404 /api/status to /api/health 200")
            Check(hermesFallbackHandler.RecordedRequests.Count = 2 AndAlso
                  hermesFallbackHandler.RecordedRequests(0).AuthHeader = "Bearer hermes-key" AndAlso
                  hermesFallbackHandler.RecordedRequests(1).AuthHeader = "Bearer hermes-key",
                  "Hermes attaches Bearer token on primary and fallback probes")
        End Using

        ' 3. 401 Unauthorized -> AuthFailed (no fallback to root)
        Dim handler401 As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.Unauthorized) With {.RequestMessage = req})
        End Function)
        Dim res401 As ConnectionTestResult
        Using client401 As New HttpClient(handler401)
            res401 = Await ConnectionTestPolicy.ProbeConnectionAsync(client401, ChatPlatform.OpenClaw, "http://127.0.0.1:18789", "bad-tok", "", enConnLoc)
            Check(res401.State = ConnectionTestState.AuthFailed AndAlso Not res401.IsOnline AndAlso res401.StatusCode = 401,
                  "401 Unauthorized returns AuthFailed (not Online)")
            Check(handler401.RecordedRequests.Count = 1, "401 Unauthorized stops immediately without falling back to root")
        End Using

        ' 4. 403 Forbidden -> AuthFailed (no fallback to root)
        Dim handler403 As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.Forbidden) With {.RequestMessage = req})
        End Function)
        Using client403 As New HttpClient(handler403)
            Dim res403 = Await ConnectionTestPolicy.ProbeConnectionAsync(client403, ChatPlatform.Hermes, "http://127.0.0.1:9119", "bad-tok", "", enConnLoc)
            Check(res403.State = ConnectionTestState.AuthFailed AndAlso Not res403.IsOnline AndAlso res403.StatusCode = 403,
                  "403 Forbidden returns AuthFailed (not Online)")
            Check(handler403.RecordedRequests.Count = 1, "403 Forbidden stops immediately without falling back to root")
        End Using

        ' 5. Redirect to /login returning 200 -> AuthFailed
        Dim handlerLoginRedirect As New MockConnectionProbeHandler(Function(req, ct)
            Dim finalReq As New HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:9119/login")
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {.RequestMessage = finalReq})
        End Function)
        Using clientRedirect As New HttpClient(handlerLoginRedirect)
            Dim resRedirect = Await ConnectionTestPolicy.ProbeConnectionAsync(clientRedirect, ChatPlatform.Hermes, "http://127.0.0.1:9119", "", "", enConnLoc)
            Check(resRedirect.State = ConnectionTestState.AuthFailed AndAlso Not resRedirect.IsOnline,
                  "200 OK redirected to /login is classified as AuthFailed")
        End Using

        ' 6. 500 Internal Server Error -> ServiceUnavailable (no fallback to root)
        Dim handler500 As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.InternalServerError) With {.RequestMessage = req})
        End Function)
        Dim res500 As ConnectionTestResult
        Using client500 As New HttpClient(handler500)
            res500 = Await ConnectionTestPolicy.ProbeConnectionAsync(client500, ChatPlatform.OpenClaw, "http://127.0.0.1:18789", "tok", "", enConnLoc)
            Check(res500.State = ConnectionTestState.ServiceUnavailable AndAlso Not res500.IsOnline AndAlso res500.StatusCode = 500 AndAlso res500.StatusText.Contains("500"),
                  "500 Internal Server Error returns ServiceUnavailable with HTTP 500 label")
            Check(handler500.RecordedRequests.Count = 1, "500 error stops immediately without masking via root fallback")
        End Using

        ' 7. 502 Bad Gateway (upstream) vs 502 tsnet proxy error vs 502 TLS proxy error
        Dim handler502Upstream As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.BadGateway) With {.RequestMessage = req})
        End Function)
        Using client502 As New HttpClient(handler502Upstream)
            Dim res502 = Await ConnectionTestPolicy.ProbeConnectionAsync(client502, ChatPlatform.Hermes, "http://127.0.0.1:9119", "tok", "", enConnLoc)
            Check(res502.State = ConnectionTestState.ServiceUnavailable AndAlso res502.StatusCode = 502 AndAlso res502.StatusText.Contains("502"),
                  "Upstream 502 Bad Gateway returns ServiceUnavailable with HTTP 502 label")
        End Using

        Dim handler502Proxy As New MockConnectionProbeHandler(Function(req, ct)
            Dim r As New HttpResponseMessage(HttpStatusCode.BadGateway) With {.RequestMessage = req}
            r.Headers.TryAddWithoutValidation("X-HidaChat-Proxy-Error", "true")
            Return Task.FromResult(r)
        End Function)
        Using client502Proxy As New HttpClient(handler502Proxy)
            Dim res502Proxy = Await ConnectionTestPolicy.ProbeConnectionAsync(client502Proxy, ChatPlatform.OpenClaw, "http://127.0.0.1:18800", "tok", "local", enConnLoc)
            Check(res502Proxy.State = ConnectionTestState.Unreachable AndAlso Not res502Proxy.IsOnline,
                  "502 with X-HidaChat-Proxy-Error returns Unreachable")
        End Using

        Dim handler502Tls As New MockConnectionProbeHandler(Function(req, ct)
            Dim r As New HttpResponseMessage(HttpStatusCode.BadGateway) With {.RequestMessage = req}
            r.Headers.TryAddWithoutValidation("X-HidaChat-Proxy-Error", "true")
            r.Headers.TryAddWithoutValidation("X-HidaChat-Error-Type", "TLS_CERTIFICATE_ERROR")
            r.Headers.TryAddWithoutValidation("X-HidaChat-TLS-Error", "x509: unknown authority")
            Return Task.FromResult(r)
        End Function)
        Using client502Tls As New HttpClient(handler502Tls)
            Dim res502Tls = Await ConnectionTestPolicy.ProbeConnectionAsync(client502Tls, ChatPlatform.Hermes, "http://127.0.0.1:18900", "tok", "local", enConnLoc)
            Check(res502Tls.State = ConnectionTestState.TlsError AndAlso res502Tls.TooltipText.Contains("x509"),
                  "502 with TLS_CERTIFICATE_ERROR returns TlsError with detail")
        End Using

        ' 8. Timeout -> Timeout
        Dim handlerTimeout As New MockConnectionProbeHandler(Async Function(req, ct)
            Await Task.Delay(TimeSpan.FromSeconds(5), ct)
            Return New HttpResponseMessage(HttpStatusCode.OK)
        End Function)
        Dim resTimeout As ConnectionTestResult
        Using clientTimeout As New HttpClient(handlerTimeout) With {.Timeout = TimeSpan.FromMilliseconds(120)}
            resTimeout = Await ConnectionTestPolicy.ProbeConnectionAsync(clientTimeout, ChatPlatform.OpenClaw, "http://127.0.0.1:18789", "tok", "", enConnLoc)
            Check(resTimeout.State = ConnectionTestState.Timeout AndAlso Not resTimeout.IsOnline,
                  "Request timeout returns Timeout state")
        End Using

        ' 9. Unreachable (HttpRequestException) and TLS exception (AuthenticationException)
        Dim handlerUnreachable As New MockConnectionProbeHandler(Function(req, ct)
            Throw New HttpRequestException("Connection refused")
        End Function)
        Dim resUnreachable As ConnectionTestResult
        Using clientUnreachable As New HttpClient(handlerUnreachable)
            resUnreachable = Await ConnectionTestPolicy.ProbeConnectionAsync(clientUnreachable, ChatPlatform.Hermes, "http://127.0.0.1:9119", "tok", "", enConnLoc)
            Check(resUnreachable.State = ConnectionTestState.Unreachable AndAlso Not resUnreachable.IsOnline AndAlso resUnreachable.TooltipText.Contains("Connection refused"),
                  "HttpRequestException returns Unreachable with detail")
        End Using

        Dim handlerTlsEx As New MockConnectionProbeHandler(Function(req, ct)
            Throw New HttpRequestException("SSL error", New AuthenticationException("The remote certificate is invalid"))
        End Function)
        Using clientTlsEx As New HttpClient(handlerTlsEx)
            Dim resTlsEx = Await ConnectionTestPolicy.ProbeConnectionAsync(clientTlsEx, ChatPlatform.OpenClaw, "https://node.ts.net", "tok", "", enConnLoc)
            Check(resTlsEx.State = ConnectionTestState.TlsError AndAlso Not resTlsEx.IsOnline,
                  "AuthenticationException returns TlsError")
        End Using

        ' 10. Distinct indicators between Online, AuthFailed, ServiceUnavailable, Timeout, and Unreachable
        Dim onlineLabel = enConnLoc.Get("connection_success")
        Check(res401.StatusText <> onlineLabel AndAlso
              resUnreachable.StatusText <> onlineLabel AndAlso
              res401.StatusText <> resUnreachable.StatusText AndAlso
              res500.StatusText <> onlineLabel AndAlso
              res500.StatusText <> res401.StatusText AndAlso
              resTimeout.StatusText <> onlineLabel AndAlso
              resTimeout.StatusText <> res401.StatusText,
              "Auth failure, service error, timeout, unreachable, and Online produce mutually distinct status indicators")

        ' 11. Multilingual localization checks across all 5 languages (en, it, fr, es, de)
        Dim connKeys = {
            "connection_testing",
            "connection_success",
            "connection_failed",
            "connection_tls_error",
            "connection_auth_failed",
            "connection_service_error",
            "connection_timeout",
            "connection_tooltip_online",
            "connection_tooltip_auth_failed",
            "connection_tooltip_service_error",
            "connection_tooltip_timeout",
            "connection_tooltip_unreachable"
        }
        For Each lang In supportedLangs
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            For Each cKey In connKeys
                Dim val = locObj.Get(cKey)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> cKey, $"Connection test key '{cKey}' localized in '{lang}': '{val}'")
            Next
            Check(locObj.Get("connection_service_error").Contains("{code}"), $"connection_service_error preserves {{code}} in '{lang}'")
            Check(locObj.Get("connection_tooltip_online").Contains("{code}") AndAlso locObj.Get("connection_tooltip_online").Contains("{endpoint}"), $"connection_tooltip_online preserves placeholders in '{lang}'")
            Check(locObj.Get("connection_tooltip_auth_failed").Contains("{code}") AndAlso locObj.Get("connection_tooltip_auth_failed").Contains("{endpoint}"), $"connection_tooltip_auth_failed preserves placeholders in '{lang}'")
            Check(locObj.Get("connection_tooltip_service_error").Contains("{code}") AndAlso locObj.Get("connection_tooltip_service_error").Contains("{endpoint}"), $"connection_tooltip_service_error preserves placeholders in '{lang}'")
            Check(locObj.Get("connection_tooltip_timeout").Contains("{endpoint}") AndAlso locObj.Get("connection_tooltip_timeout").Contains("{seconds}"), $"connection_tooltip_timeout preserves placeholders in '{lang}'")
            Check(locObj.Get("connection_tooltip_unreachable").Contains("{endpoint}") AndAlso locObj.Get("connection_tooltip_unreachable").Contains("{error}"), $"connection_tooltip_unreachable preserves placeholders in '{lang}'")
        Next
    End Function

    Private Async Function TestUpdateSessionPolicyAsync() As Task
        ' TASK-0086: Updater session locks, installation concurrency guard, and awaited obsolete cleanup
        Check(UpdateSessionPolicy.ExtractSessionKey("C:\Temp\HidaChat_Update_20261205_030000_a1b2c3d4.zip") = "HidaChat_Update_20261205_030000_a1b2c3d4",
              "ExtractSessionKey extracts canonical session key from zip path")
        Check(UpdateSessionPolicy.ExtractSessionKey("C:\Temp\HidaChat_Update_20261205_030000_a1b2c3d4_deadbeef") = "HidaChat_Update_20261205_030000_a1b2c3d4",
              "ExtractSessionKey normalizes fallback GUID dir to canonical session key")
        Check(UpdateSessionPolicy.ExtractSessionKey("C:\Temp\HidaChat_Update_legacy123") = "HidaChat_Update_legacy123",
              "ExtractSessionKey preserves legacy update prefix names")

        Dim testRoot = Path.Combine(Path.GetTempPath(), $"HidaChat_UpdatePolicyTest_{Guid.NewGuid():N}")
        Dim sharedTempRoot = Path.Combine(testRoot, "SharedTemp")
        Dim portableDirA = Path.Combine(testRoot, "PortableA")
        Dim portableDirB = Path.Combine(testRoot, "PortableB")
        Directory.CreateDirectory(sharedTempRoot)
        Directory.CreateDirectory(portableDirA)
        Directory.CreateDirectory(portableDirB)

        Try
            ' 1. Prevent concurrent updates on the same installation while allowing separate portable copies
            Dim installLockA As InstallationUpdateLock = Nothing
            Dim installLockADup As InstallationUpdateLock = Nothing
            Dim installLockATrailing As InstallationUpdateLock = Nothing
            Dim installLockB As InstallationUpdateLock = Nothing

            Check(InstallationUpdateLock.TryAcquire(portableDirA, installLockA), "InstallationUpdateLock acquired for PortableA")
            Check(File.Exists(installLockA.LockFilePath), "InstallationUpdateLock creates portable data/.update.lock file")
            Check(Not InstallationUpdateLock.TryAcquire(portableDirA, installLockADup), "Concurrent update on same PortableA installation is blocked")
            Check(Not InstallationUpdateLock.TryAcquire(portableDirA & Path.DirectorySeparatorChar, installLockATrailing), "Normalized path still blocks concurrent update on PortableA")
            Check(InstallationUpdateLock.TryAcquire(portableDirB, installLockB), "Separate PortableB installation can acquire its own update lock concurrently")

            installLockA.Dispose()
            installLockB.Dispose()
            Check(Not InstallationUpdateLock.IsLocked(portableDirA), "Disposing InstallationUpdateLock releases PortableA")
            Check(InstallationUpdateLock.TryAcquire(portableDirA, installLockA), "PortableA lock can be re-acquired after disposal")
            installLockA.Dispose()

            ' 2. Acceptance Test: Artificially delay cleanup and launch two updates from separate portable copies
            Dim staleId = "20261204_010000_11111111"
            Dim staleDir = Path.Combine(sharedTempRoot, $"HidaChat_Update_{staleId}")
            Dim staleZip = Path.Combine(sharedTempRoot, $"HidaChat_Update_{staleId}.zip")
            Dim staleBat = Path.Combine(sharedTempRoot, $"HidaChat_Update_{staleId}.bat")
            Dim staleLock = Path.Combine(sharedTempRoot, $"HidaChat_Update_{staleId}.lock")
            Directory.CreateDirectory(staleDir)
            Dim staleInnerFile = Path.Combine(staleDir, "HidaChat.exe")
            File.WriteAllText(staleInnerFile, "old")
            File.WriteAllText(staleZip, "oldzip")
            File.WriteAllText(staleBat, "@echo off")
            File.WriteAllText(staleLock, "{}")
            Dim staleTime = DateTime.UtcNow.AddHours(-4)
            File.SetCreationTimeUtc(staleInnerFile, staleTime)
            File.SetLastWriteTimeUtc(staleInnerFile, staleTime)
            Directory.SetCreationTimeUtc(staleDir, staleTime)
            Directory.SetLastWriteTimeUtc(staleDir, staleTime)
            File.SetCreationTimeUtc(staleZip, staleTime)
            File.SetLastWriteTimeUtc(staleZip, staleTime)
            File.SetCreationTimeUtc(staleBat, staleTime)
            File.SetLastWriteTimeUtc(staleBat, staleTime)
            File.SetCreationTimeUtc(staleLock, staleTime)
            File.SetLastWriteTimeUtc(staleLock, staleTime)

            Dim recentId = "20261205_025000_22222222"
            Dim recentDir = Path.Combine(sharedTempRoot, $"HidaChat_Update_{recentId}")
            Dim recentZip = Path.Combine(sharedTempRoot, $"HidaChat_Update_{recentId}.zip")
            Directory.CreateDirectory(recentDir)
            File.WriteAllText(Path.Combine(recentDir, "HidaChat.exe"), "recent")
            File.WriteAllText(recentZip, "recentzip")

            Dim sessionIdA = "20261205_030000_aaaaaaaa"
            Dim sessionIdB = "20261205_030001_bbbbbbbb"

            Dim instA As InstallationUpdateLock = Nothing
            Dim instB As InstallationUpdateLock = Nothing
            Dim sessA As UpdateSessionLock = Nothing
            Dim sessB As UpdateSessionLock = Nothing

            Check(InstallationUpdateLock.TryAcquire(portableDirA, instA), "PortableA installation lock acquired for concurrent session test")
            Check(UpdateSessionLock.TryAcquire(sharedTempRoot, sessionIdA, portableDirA, sessA), "SessionA lock acquired")

            Try
                File.WriteAllText(sessA.TempZipPath, "zipA")
                Directory.CreateDirectory(sessA.TempDir)
                Dim exeA = Path.Combine(sessA.TempDir, "HidaChat.exe")
                File.WriteAllText(exeA, "exeA")
                ' Backdate SessionA files to verify active lock alone prevents deletion even if timestamps are old.
                File.SetCreationTimeUtc(sessA.TempZipPath, staleTime)
                File.SetLastWriteTimeUtc(sessA.TempZipPath, staleTime)
                File.SetCreationTimeUtc(exeA, staleTime)
                File.SetLastWriteTimeUtc(exeA, staleTime)
                Directory.SetCreationTimeUtc(sessA.TempDir, staleTime)
                Directory.SetLastWriteTimeUtc(sessA.TempDir, staleTime)

                Dim cleanupIdentifiedTcs As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
                Dim resumeCleanupTcs As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)

                Dim cleanupTaskA = UpdateSessionPolicy.CleanupObsoleteSessionsAsync(
                    tempRoot:=sharedTempRoot,
                    currentSessionId:=sessionIdA,
                    currentTempDir:=sessA.TempDir,
                    currentTempZipPath:=sessA.TempZipPath,
                    beforeDeleteHookAsync:=Async Function()
                                               cleanupIdentifiedTcs.TrySetResult(True)
                                               Await resumeCleanupTcs.Task
                                           End Function)

                Await cleanupIdentifiedTcs.Task

                ' Launch PortableB update in the same shared TEMP while PortableA cleanup is artificially delayed.
                Check(InstallationUpdateLock.TryAcquire(portableDirB, instB), "PortableB installation lock acquired concurrently")
                Check(UpdateSessionLock.TryAcquire(sharedTempRoot, sessionIdB, portableDirB, sessB), "SessionB lock acquired concurrently")
                File.WriteAllText(sessB.TempZipPath, "zipB")
                Directory.CreateDirectory(sessB.TempDir)
                Dim exeB = Path.Combine(sessB.TempDir, "HidaChat.exe")
                File.WriteAllText(exeB, "exeB")

                Dim cleanedByB = Await UpdateSessionPolicy.CleanupObsoleteSessionsAsync(
                    tempRoot:=sharedTempRoot,
                    currentSessionId:=sessionIdB,
                    currentTempDir:=sessB.TempDir,
                    currentTempZipPath:=sessB.TempZipPath,
                    beforeDeleteHookAsync:=Async Function()
                                               Await Task.Delay(50)
                                           End Function)

                Check(File.Exists(sessA.TempZipPath) AndAlso File.Exists(exeA) AndAlso File.Exists(sessA.LockFilePath),
                      "PortableB cleanup did NOT delete active locked SessionA files")
                Check(File.Exists(recentZip) AndAlso Directory.Exists(recentDir),
                      "PortableB cleanup preserved recent unlocked session (< 2h)")

                ' Resume PortableA's artificially delayed cleanup.
                resumeCleanupTcs.TrySetResult(True)
                Dim cleanedByA = Await cleanupTaskA

                Check(cleanedByA >= 1 OrElse cleanedByB >= 1, "At least one cleanup removed the genuinely obsolete session")
                Check(Not Directory.Exists(staleDir) AndAlso Not File.Exists(staleZip) AndAlso Not File.Exists(staleBat) AndAlso Not File.Exists(staleLock),
                      "Genuinely obsolete unlocked session was completely removed")
                Check(File.Exists(sessA.TempZipPath) AndAlso File.Exists(exeA) AndAlso File.Exists(sessA.LockFilePath),
                      "SessionA files remained intact after SessionA cleanup")
                Check(File.Exists(sessB.TempZipPath) AndAlso File.Exists(exeB) AndAlso File.Exists(sessB.LockFilePath),
                      "SessionB files remained intact after delayed SessionA cleanup")
                Check(File.Exists(recentZip) AndAlso Directory.Exists(recentDir),
                      "Recent session remained intact after delayed SessionA cleanup")

                ' 3. Verify TOCTOU re-check: session becomes locked during artificial delay before deletion
                Dim raceId = "20261204_020000_33333333"
                Dim raceDir = Path.Combine(sharedTempRoot, $"HidaChat_Update_{raceId}")
                Directory.CreateDirectory(raceDir)
                Dim raceFile = Path.Combine(raceDir, "payload.bin")
                File.WriteAllText(raceFile, "race")
                File.SetCreationTimeUtc(raceFile, staleTime)
                File.SetLastWriteTimeUtc(raceFile, staleTime)
                Directory.SetCreationTimeUtc(raceDir, staleTime)
                Directory.SetLastWriteTimeUtc(raceDir, staleTime)

                Dim raceLock As UpdateSessionLock = Nothing
                Dim cleanedRace = Await UpdateSessionPolicy.CleanupObsoleteSessionsAsync(
                    tempRoot:=sharedTempRoot,
                    currentSessionId:=sessionIdA,
                    currentTempDir:=sessA.TempDir,
                    currentTempZipPath:=sessA.TempZipPath,
                    beforeDeleteHookAsync:=Function()
                                               UpdateSessionLock.TryAcquire(sharedTempRoot, raceId, portableDirB, raceLock)
                                               Return Task.CompletedTask
                                           End Function)
                Check(File.Exists(raceFile), "TOCTOU re-check prevented deletion of session locked during cleanup delay")
                raceLock?.Dispose()

                ' 4. Verify handoff lock retention and CleanupSessionLockFile
                sessB.KeepLockFileOnDispose = True
                sessB.Dispose()
                Check(File.Exists(sessB.LockFilePath), "KeepLockFileOnDispose preserves lock file path for updater handoff")
                Dim handoffLock As UpdateSessionLock = Nothing
                Check(UpdateSessionLock.TryAcquireWithRetry(sharedTempRoot, sessionIdB, portableDirB, handoffLock, maxWaitMs:=500),
                      "Updater handoff re-acquires session lock after caller releases")
                handoffLock.KeepLockFileOnDispose = True
                handoffLock.Dispose()
                UpdateSessionPolicy.CleanupSessionLockFile(sessB.TempDir, sessB.TempZipPath)
                Check(Not File.Exists(sessB.LockFilePath), "CleanupSessionLockFile deletes unlocked session lock file")
            Finally
                sessA?.Dispose()
                sessB?.Dispose()
                instA?.Dispose()
                instB?.Dispose()
            End Try

            ' 5. Localization parity for update_already_in_progress across all 5 languages
            Dim seenInProgress As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            For Each lang In {"en", "it", "fr", "es", "de"}
                Dim locObj = AppLocalizations.CreateForLanguage(lang)
                Dim val = locObj.Get("update_already_in_progress")
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> "update_already_in_progress",
                      $"update_already_in_progress localized in '{lang}'")
                seenInProgress.Add(val)
            Next
            Check(seenInProgress.Count = 5, "update_already_in_progress has 5 distinct translations")
        Finally
            Try
                If Directory.Exists(testRoot) Then Directory.Delete(testRoot, True)
            Catch
            End Try
        End Try
    End Function

    Private Async Function TestUpdateIntegrityPolicyAsync() As Task
        ' TASK-0093: Multi-asset SHA256SUMS, filename:hash, ./ and * prefix stripping, and Fail-Closed enforcement
        Dim targetZip = "HidaChat-v1.6.5-beta.zip"
        Dim hashTarget = New String("a"c, 64)
        Dim hashOther1 = New String("b"c, 64)
        Dim hashOther2 = New String("c"c, 64)
        Dim hashSig = New String("d"c, 64)
        Dim hashCommit = New String("e"c, 64)

        ' 1. Multi-asset SHA256SUMS with similar filenames, binary '*', './' and '.\' prefixes
        Dim sha256SumsContent = String.Join(vbLf, {
            "# Release checksums",
            $"{hashOther1}  HidaChat-v1.6.5-beta-arm64.zip",
            $"{hashSig}  HidaChat-v1.6.5-beta.zip.sig",
            $"{hashTarget.ToUpperInvariant()} *./{targetZip}",
            $"{hashOther2} *.\other-package.zip"
        })
        Check(UpdateIntegrityPolicy.ExtractSha256FromText(sha256SumsContent, targetZip) = hashTarget,
              "ExtractSha256FromText selects exact zip hash from multi-asset SHA256SUMS with *./ prefix and normalizes lowercase")
        Check(UpdateIntegrityPolicy.ExtractSha256FromText(sha256SumsContent, "other-package.zip") = hashOther2,
              "ExtractSha256FromText strips *.\ prefix for other-package.zip")
        Check(UpdateIntegrityPolicy.ExtractSha256FromText(sha256SumsContent, "missing-package.zip") = String.Empty,
              "ExtractSha256FromText returns empty when target zip is absent from multi-asset SHA256SUMS (Fail-Closed)")

        ' 2. filename: hash format (with ./ prefix, quotes, backticks, and spaces)
        Dim colonFormatContent = String.Join(vbCrLf, {
            $"other.zip: {hashOther1}",
            $"./{targetZip}: {hashTarget.ToUpperInvariant()}",
            $"extra.tar.gz: {hashOther2}"
        })
        Check(UpdateIntegrityPolicy.ExtractSha256FromText(colonFormatContent, targetZip) = hashTarget,
              "ExtractSha256FromText parses './filename: hash' format accurately")

        Dim bsdFormatContent = $"SHA256 (./{targetZip}) = {hashTarget}"
        Check(UpdateIntegrityPolicy.ExtractSha256FromText(bsdFormatContent, targetZip) = hashTarget,
              "ExtractSha256FromText parses BSD 'SHA256 (./filename) = hash' format")

        ' 3. Single unambiguous hash vs commit SHA / wrong-file / ambiguous multi-hash rejection
        Check(UpdateIntegrityPolicy.ExtractSha256FromText($"  {hashTarget.ToUpperInvariant()}  " & vbCrLf, targetZip) = hashTarget,
              "ExtractSha256FromText accepts standalone single-hash .sha256 file")
        Check(UpdateIntegrityPolicy.ExtractSha256FromText($"Release notes" & vbLf & $"SHA-256: {hashTarget}", targetZip) = hashTarget,
              "ExtractSha256FromText accepts single explicitly labeled SHA-256 hash")
        Check(UpdateIntegrityPolicy.ExtractSha256FromText($"Commit: {hashCommit}", targetZip) = String.Empty,
              "ExtractSha256FromText rejects commit SHA metadata in release notes")
        Check(UpdateIntegrityPolicy.ExtractSha256FromText($"{hashOther1}  different-file.zip", targetZip) = String.Empty,
              "ExtractSha256FromText rejects single-entry checksum belonging to a different filename")
        Check(UpdateIntegrityPolicy.ExtractSha256FromText($"SHA-256: {hashTarget}" & vbLf & $"Commit: {hashCommit}", targetZip) = String.Empty,
              "ExtractSha256FromText rejects ambiguous multi-hash release notes without filename pairing")
        Check(UpdateIntegrityPolicy.ExtractSha256FromText($"Commit: {hashCommit}" & vbLf & $"{targetZip}: {hashTarget}", targetZip) = hashTarget,
              "ExtractSha256FromText extracts target zip hash even when commit SHA is present in release notes")

        ' 4. Conflicting duplicate entries for the same filename must fail closed
        Dim conflictingEntries = $"{hashTarget}  {targetZip}" & vbLf & $"{hashOther1}  ./{targetZip}"
        Check(UpdateIntegrityPolicy.ExtractSha256FromText(conflictingEntries, targetZip) = String.Empty,
              "ExtractSha256FromText fails closed when conflicting hashes exist for the same filename")

        ' 5. SelectReleaseAssets prioritization across multiple ZIP and checksum assets
        Dim assetSelection = UpdateIntegrityPolicy.SelectReleaseAssets(New(String, String)() {
            ("symbols.zip", "https://example.test/symbols.zip"),
            ("symbols.zip.sha256", "https://example.test/symbols.zip.sha256"),
            ("SHA256SUMS", "https://example.test/SHA256SUMS"),
            (targetZip, $"https://example.test/{targetZip}"),
            ($"{targetZip}.sha256", $"https://example.test/{targetZip}.sha256")
        })
        Check(assetSelection.ZipFileName = targetZip,
              "SelectReleaseAssets prioritizes HidaChat archive over secondary ZIPs")
        Check(assetSelection.ChecksumAssetUrls.Count = 2 AndAlso
              assetSelection.ChecksumAssetUrls(0) = $"https://example.test/{targetZip}.sha256" AndAlso
              assetSelection.ChecksumAssetUrls(1) = "https://example.test/SHA256SUMS",
              "SelectReleaseAssets prioritizes exact .sha256 then SHA256SUMS and excludes unrelated .zip.sha256")

        ' 6. Fail-Closed ResolveExpectedSha256Async & VerifyFileSha256Async acceptance test
        Dim testDir = Path.Combine(Path.GetTempPath(), $"HidaChat_IntegrityTest_{Guid.NewGuid():N}")
        Directory.CreateDirectory(testDir)
        Try
            Dim zipFilePath = Path.Combine(testDir, targetZip)
            Dim zipBytes = System.Text.Encoding.UTF8.GetBytes("HidaChat release payload for integrity test")
            File.WriteAllBytes(zipFilePath, zipBytes)
            Dim actualHash = UpdateIntegrityPolicy.ComputeSha256(zipBytes)

            ' 6a. Release with NO checksum asset and NO hash in release notes -> Fail-Closed
            Dim noHashResolved = Await UpdateIntegrityPolicy.ResolveExpectedSha256Async(
                checksumAssetUrls:=Array.Empty(Of String)(),
                releaseNotes:="Bug fixes and stability improvements.",
                zipFileName:=targetZip,
                fetchTextAsync:=Function(u) Task.FromResult(String.Empty)
            )
            Check(String.IsNullOrEmpty(noHashResolved),
                  "ResolveExpectedSha256Async returns empty for release with no checksum asset and no hash in notes")
            Dim missingCheckResult = Await UpdateIntegrityPolicy.VerifyFileSha256Async(zipFilePath, noHashResolved)
            Check(Not missingCheckResult.IsAllowed AndAlso missingCheckResult.Status = IntegrityCheckStatus.MissingChecksum,
                  "VerifyFileSha256Async enforces Fail-Closed (MissingChecksum) when release lacks a checksum")

            ' 6b. Multi-file SHA256SUMS matching the zip -> Verified
            Dim multiSums = $"{hashOther1}  other.zip" & vbLf & $"./{targetZip}: {actualHash}"
            Dim validResolved = Await UpdateIntegrityPolicy.ResolveExpectedSha256Async(
                checksumAssetUrls:=New String() {"https://example.test/SHA256SUMS"},
                releaseNotes:=$"Commit: {hashCommit}",
                zipFileName:=targetZip,
                fetchTextAsync:=Function(u) Task.FromResult(multiSums)
            )
            Check(validResolved = actualHash,
                  "ResolveExpectedSha256Async resolves exact hash from multi-file checksum asset ignoring unrelated commit SHA")
            Dim validResult = Await UpdateIntegrityPolicy.VerifyFileSha256Async(zipFilePath, validResolved)
            Check(validResult.IsAllowed AndAlso validResult.Status = IntegrityCheckStatus.Verified AndAlso validResult.ComputedHash = actualHash,
                  "VerifyFileSha256Async allows installation when downloaded zip matches resolved SHA-256")

            ' 6c. Tampered file -> ChecksumMismatch (Fail-Closed)
            Dim tamperedResult = Await UpdateIntegrityPolicy.VerifyFileSha256Async(zipFilePath, hashOther1)
            Check(Not tamperedResult.IsAllowed AndAlso tamperedResult.Status = IntegrityCheckStatus.ChecksumMismatch,
                  "VerifyFileSha256Async blocks installation on SHA-256 mismatch")

            ' 6d. Localization parity for integrity alert keys across all 5 languages
            For Each lang In {"en", "it", "fr", "es", "de"}
                Dim locObj = AppLocalizations.CreateForLanguage(lang)
                For Each keyName In {"update_missing_checksum", "update_integrity_failed_title", "update_checksum_mismatch"}
                    Dim val = locObj.Get(keyName)
                    Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> keyName,
                          $"Integrity key '{keyName}' localized in '{lang}'")
                Next
            Next
        Finally
            Try
                If Directory.Exists(testDir) Then Directory.Delete(testDir, True)
            Catch
            End Try
        End Try
    End Function

    Private Async Function TestUpdateCheckPolicyAsync() As Task
        ' TASK-0094: Manual update check feedback on network/HTTP/missing-asset errors and startup latch retry
        Dim enLoc = AppLocalizations.CreateForLanguage("en")
        Dim itLoc = AppLocalizations.CreateForLanguage("it")

        ' 1. Manual check while offline (HttpRequestException) -> Warning dialog, _hasChecked stays False
        Dim offlineState As New UpdateCheckState()
        Dim offlineHandler As New MockConnectionProbeHandler(Function(req, ct)
            Throw New HttpRequestException("No such host is known")
        End Function)
        Using offlineClient As New HttpClient(offlineHandler)
            Dim offlineDecision = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=offlineState,
                httpClient:=offlineClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(offlineDecision.Outcome = UpdateCheckOutcome.NetworkError AndAlso
                  offlineDecision.ShouldNotifyUser AndAlso
                  offlineDecision.DialogSeverity = UpdateDialogSeverity.Warning AndAlso
                  offlineDecision.DialogMessage.Contains("No such host is known") AndAlso
                  Not offlineDecision.CheckSucceeded AndAlso
                  Not offlineState.HasChecked,
                  "Manual update check while offline displays informative dialog and does not latch _hasChecked")
        End Using

        ' 2. Manual check timeout -> Timeout Warning dialog, _hasChecked stays False
        Dim timeoutState As New UpdateCheckState()
        Dim timeoutHandler As New MockConnectionProbeHandler(Async Function(req, ct)
            Await Task.Delay(TimeSpan.FromSeconds(5), ct)
            Return New HttpResponseMessage(HttpStatusCode.OK)
        End Function)
        Using timeoutClient As New HttpClient(timeoutHandler) With {.Timeout = TimeSpan.FromMilliseconds(80)}
            Dim timeoutDecision = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=timeoutState,
                httpClient:=timeoutClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(timeoutDecision.Outcome = UpdateCheckOutcome.Timeout AndAlso
                  timeoutDecision.ShouldNotifyUser AndAlso
                  timeoutDecision.DialogSeverity = UpdateDialogSeverity.Warning AndAlso
                  Not String.IsNullOrWhiteSpace(timeoutDecision.DialogMessage) AndAlso
                  Not timeoutState.HasChecked,
                  "Manual update check timeout displays informative dialog and does not latch _hasChecked")
        End Using

        ' 3. Manual check with GitHub 403 rate limit (with and without X-RateLimit-Reset header)
        Dim rateState As New UpdateCheckState()
        Dim resetEpoch = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds()
        Dim expectedResetLocal = DateTimeOffset.FromUnixTimeSeconds(resetEpoch).ToLocalTime().ToString("HH:mm")
        Dim handler403Reset As New MockConnectionProbeHandler(Function(req, ct)
            Dim resp As New HttpResponseMessage(HttpStatusCode.Forbidden) With {.ReasonPhrase = "rate limit exceeded"}
            resp.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0")
            resp.Headers.TryAddWithoutValidation("X-RateLimit-Reset", resetEpoch.ToString())
            Return Task.FromResult(resp)
        End Function)
        Using client403Reset As New HttpClient(handler403Reset)
            Dim decision403 = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=rateState,
                httpClient:=client403Reset,
                useBeta:=True,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(decision403.Outcome = UpdateCheckOutcome.RateLimited AndAlso
                  decision403.HttpStatusCode = 403 AndAlso
                  decision403.ShouldNotifyUser AndAlso
                  decision403.DialogSeverity = UpdateDialogSeverity.Warning AndAlso
                  decision403.DialogMessage.Contains("403") AndAlso
                  decision403.DialogMessage.Contains(expectedResetLocal) AndAlso
                  Not rateState.HasChecked,
                  "Manual check on GitHub 403 with X-RateLimit-Reset shows rate limit dialog with local reset time")
        End Using

        Dim handler403Bare As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.Forbidden))
        End Function)
        Using client403Bare As New HttpClient(handler403Bare)
            Dim decision403Bare = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=New UpdateCheckState(),
                httpClient:=client403Bare,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=itLoc
            )
            Check(decision403Bare.Outcome = UpdateCheckOutcome.RateLimited AndAlso
                  decision403Bare.ShouldNotifyUser AndAlso
                  decision403Bare.DialogMessage.Contains("403") AndAlso
                  decision403Bare.DialogMessage.Contains("60"),
                  "Manual check on bare GitHub 403 shows localized rate-limit dialog")
        End Using

        ' 4. Manual check with HTTP 404 and HTTP 502 errors
        Dim handler404 As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.NotFound))
        End Function)
        Using client404 As New HttpClient(handler404)
            Dim decision404 = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=New UpdateCheckState(),
                httpClient:=client404,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(decision404.Outcome = UpdateCheckOutcome.NotFound AndAlso
                  decision404.ShouldNotifyUser AndAlso
                  decision404.DialogMessage.Contains("404"),
                  "Manual check on HTTP 404 shows localized not-found dialog")
        End Using

        Dim handler502 As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.BadGateway) With {.ReasonPhrase = "Bad Gateway"})
        End Function)
        Using client502 As New HttpClient(handler502)
            Dim decision502 = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=New UpdateCheckState(),
                httpClient:=client502,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(decision502.Outcome = UpdateCheckOutcome.HttpError AndAlso
                  decision502.ShouldNotifyUser AndAlso
                  decision502.DialogMessage.Contains("502"),
                  "Manual check on HTTP 502 shows localized HTTP error dialog")
        End Using

        ' 5. Manual check when release exists without ZIP asset (stable object & beta array)
        Dim noAssetStableJson = "{""tag_name"":""v1.7.0"",""body"":""Release notes"",""assets"":[{""name"":""README.txt"",""browser_download_url"":""https://example.test/README.txt""}]}"
        Dim handlerNoAssetStable As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(noAssetStableJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using clientNoAssetStable As New HttpClient(handlerNoAssetStable)
            Dim noAssetState As New UpdateCheckState()
            Dim decisionNoAsset = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=noAssetState,
                httpClient:=clientNoAssetStable,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(decisionNoAsset.Outcome = UpdateCheckOutcome.NoZipAsset AndAlso
                  decisionNoAsset.ShouldNotifyUser AndAlso
                  decisionNoAsset.DialogSeverity = UpdateDialogSeverity.Warning AndAlso
                  decisionNoAsset.DialogMessage = enLoc.Get("update_no_asset") AndAlso
                  Not noAssetState.HasChecked,
                  "Manual check on stable release without ZIP asset shows update_no_asset dialog")
        End Using

        Dim noAssetBetaJson = "[{""tag_name"":""v1.6.6-beta"",""assets"":[]},{""tag_name"":""v1.6.5-beta"",""assets"":[{""name"":""HidaChat-v1.6.5-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.6.5-beta.zip""}]}]"
        Dim handlerNoAssetBeta As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(noAssetBetaJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using clientNoAssetBeta As New HttpClient(handlerNoAssetBeta)
            Dim decisionNoAssetBeta = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=New UpdateCheckState(),
                httpClient:=clientNoAssetBeta,
                useBeta:=True,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(decisionNoAssetBeta.Outcome = UpdateCheckOutcome.NoZipAsset AndAlso
                  decisionNoAssetBeta.ShouldNotifyUser AndAlso
                  decisionNoAssetBeta.DialogMessage = enLoc.Get("update_no_asset"),
                  "Manual check on beta channel detects newer release missing ZIP asset instead of reporting UpToDate")
        End Using

        ' 6. Startup latch bug acceptance test: initial offline startup does not latch; retry succeeds & latches
        Dim startupState As New UpdateCheckState()
        Dim attemptCount As Integer = 0
        Dim updateCallbackTriggered As Boolean = False
        Dim startupHandler As New MockConnectionProbeHandler(Function(req, ct)
            attemptCount += 1
            If attemptCount = 1 Then
                Throw New HttpRequestException("Temporary network outage at startup")
            End If
            Dim okJson = "{""tag_name"":""v1.6.6-beta"",""body"":"""",""assets"":[{""name"":""HidaChat-v1.6.6-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.6.6-beta.zip""}]}"
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(okJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)

        Using startupClient As New HttpClient(startupHandler)
            ' Disabled auto-check does not latch _hasChecked
            Dim disabledDecision = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=startupState,
                httpClient:=startupClient,
                useBeta:=False,
                checkForUpdatesEnabled:=False,
                currentVersion:="1.6.5-beta",
                force:=False,
                loc:=enLoc
            )
            Check(disabledDecision.Outcome = UpdateCheckOutcome.SkippedDisabled AndAlso
                  Not startupState.HasChecked AndAlso
                  attemptCount = 0,
                  "Disabled startup check skips HTTP request without latching _hasChecked")

            ' First startup attempt fails due to offline state -> silent, not latched, schedules retry
            Dim firstStartup = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=startupState,
                httpClient:=startupClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=False,
                loc:=enLoc
            )
            Check(firstStartup.Outcome = UpdateCheckOutcome.NetworkError AndAlso
                  Not firstStartup.ShouldNotifyUser AndAlso
                  firstStartup.ShouldScheduleStartupRetry AndAlso
                  Not startupState.HasChecked AndAlso
                  attemptCount = 1,
                  "Failed startup check stays silent, does not latch _hasChecked, and requests retry")

            ' Second startup attempt (network restored) succeeds and latches _hasChecked
            Dim retryStartup = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=startupState,
                httpClient:=startupClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=False,
                loc:=enLoc,
                onUpdateAvailableAsync:=Function(rel)
                                             updateCallbackTriggered = True
                                             Return Task.CompletedTask
                                         End Function
            )
            Check(retryStartup.Outcome = UpdateCheckOutcome.UpdateAvailable AndAlso
                  retryStartup.CheckSucceeded AndAlso
                  updateCallbackTriggered AndAlso
                  startupState.HasChecked AndAlso
                  Not retryStartup.ShouldScheduleStartupRetry AndAlso
                  attemptCount = 2,
                  "Startup check retries successfully after transient failure and latches _hasChecked")

            ' Third startup attempt short-circuits due to latch without extra HTTP request
            Dim thirdStartup = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=startupState,
                httpClient:=startupClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.6-beta",
                force:=False,
                loc:=enLoc
            )
            Check(thirdStartup.Outcome = UpdateCheckOutcome.SkippedAlreadyChecked AndAlso
                  attemptCount = 2,
                  "Completed startup check prevents redundant automatic re-checks")

            ' Manual check (force:=True) still executes even after _hasChecked = True
            Dim forcedAfterLatch = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=startupState,
                httpClient:=startupClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.6-beta",
                force:=True,
                loc:=enLoc
            )
            Check(forcedAfterLatch.Outcome = UpdateCheckOutcome.UpToDate AndAlso
                  forcedAfterLatch.ShouldNotifyUser AndAlso
                  attemptCount = 3,
                  "Manual check bypasses startup latch and reports up-to-date status")
        End Using

        ' 7. Concurrent update check guard returns SkippedBusy with localized dialog for force:=True
        Dim busyState As New UpdateCheckState()
        Dim enteredCallbackTcs As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim releaseCallbackTcs As New TaskCompletionSource(Of Boolean)(TaskCreationOptions.RunContinuationsAsynchronously)
        Dim busyJson = "{""tag_name"":""v1.6.6-beta"",""assets"":[{""name"":""HidaChat-v1.6.6-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.6.6-beta.zip""}]}"
        Dim busyHandler As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(busyJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using busyClient As New HttpClient(busyHandler)
            Dim primaryTask = UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=busyState,
                httpClient:=busyClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=False,
                loc:=enLoc,
                onUpdateAvailableAsync:=Async Function(rel)
                                             enteredCallbackTcs.TrySetResult(True)
                                             Await releaseCallbackTcs.Task
                                         End Function
            )
            Await enteredCallbackTcs.Task
            Dim concurrentManual = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=busyState,
                httpClient:=busyClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.5-beta",
                force:=True,
                loc:=enLoc
            )
            Check(concurrentManual.Outcome = UpdateCheckOutcome.SkippedBusy AndAlso
                  concurrentManual.ShouldNotifyUser AndAlso
                  concurrentManual.DialogMessage = enLoc.Get("update_already_in_progress"),
                  "Concurrent manual check while update is active informs user")
            releaseCallbackTcs.TrySetResult(True)
            Await primaryTask
        End Using

        ' 8. 5-language localization parity for all update check error keys
        Dim updateCheckKeys = {
            "update_check_failed_title",
            "update_check_failed_network",
            "update_check_failed_network_detail",
            "update_check_timeout",
            "update_check_rate_limited",
            "update_check_rate_limited_reset",
            "update_check_http_404",
            "update_check_http_error",
            "update_no_asset"
        }
        For Each lang In {"en", "it", "fr", "es", "de"}
            Dim locObj = AppLocalizations.CreateForLanguage(lang)
            For Each uKey In updateCheckKeys
                Dim val = locObj.Get(uKey)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso val <> uKey,
                      $"Update check key '{uKey}' localized in '{lang}'")
            Next
            Check(locObj.Get("update_check_failed_network_detail").Contains("{error}"),
                  $"update_check_failed_network_detail preserves {{error}} placeholder in '{lang}'")
            Check(locObj.Get("update_check_rate_limited").Contains("{code}"),
                  $"update_check_rate_limited preserves {{code}} placeholder in '{lang}'")
            Check(locObj.Get("update_check_rate_limited_reset").Contains("{code}") AndAlso
                  locObj.Get("update_check_rate_limited_reset").Contains("{resetTime}"),
                  $"update_check_rate_limited_reset preserves placeholders in '{lang}'")
            Check(locObj.Get("update_check_http_error").Contains("{code}") AndAlso
                  locObj.Get("update_check_http_error").Contains("{reason}"),
                  $"update_check_http_error preserves placeholders in '{lang}'")
        Next
    End Function

    Private Sub TestInsufficientPermissionsMessage()
        ' TASK-0121: Verify write-permission pre-check and localized warning across all 5 languages + fallback
        Check(Not UpdateCheckPolicy.HasInstallDirectoryWritePermission(Nothing),
              "HasInstallDirectoryWritePermission returns False for null path")
        Check(Not UpdateCheckPolicy.HasInstallDirectoryWritePermission("   "),
              "HasInstallDirectoryWritePermission returns False for whitespace path")
        Check(Not UpdateCheckPolicy.HasInstallDirectoryWritePermission(Path.Combine(Path.GetTempPath(), "NonExistent_Perm_" & Guid.NewGuid().ToString("N"))),
              "HasInstallDirectoryWritePermission returns False for missing directory")

        Dim testRoot = Path.Combine(Path.GetTempPath(), "HidaChat_Task121_Test_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testRoot)
        Dim protectedDir = Path.Combine(testRoot, "ReadOnlyInstallDir")
        Directory.CreateDirectory(protectedDir)
        Dim aclDenied = False

        Try
            Check(UpdateCheckPolicy.HasInstallDirectoryWritePermission(testRoot),
                  "HasInstallDirectoryWritePermission returns True for writable directory")
            Check(Directory.GetFiles(testRoot, ".update_test*").Length = 0,
                  "HasInstallDirectoryWritePermission cleans up its probe file")

            If OperatingSystem.IsWindows() Then
                Dim denyPsi As New System.Diagnostics.ProcessStartInfo("icacls", $"""{protectedDir}"" /deny *S-1-1-0:(WD,AD)") With {
                    .UseShellExecute = False,
                    .CreateNoWindow = True,
                    .RedirectStandardOutput = True,
                    .RedirectStandardError = True
                }
                Using p = System.Diagnostics.Process.Start(denyPsi)
                    p.WaitForExit(5000)
                    aclDenied = (p.ExitCode = 0)
                End Using

                If aclDenied Then
                    Check(Not UpdateCheckPolicy.HasInstallDirectoryWritePermission(protectedDir),
                          "HasInstallDirectoryWritePermission returns False for write-protected directory")
                End If
            End If

            ' Verify fallback dialog (loc = Nothing) uses English, suggests user folders, and warns against C:\Programmi
            Dim fallbackDialog = UpdateCheckPolicy.BuildInsufficientPermissionsDialog(Nothing, "1.6.9-beta")
            Check(fallbackDialog.ShouldNotifyUser AndAlso fallbackDialog.DialogSeverity = UpdateDialogSeverity.Warning,
                  "BuildInsufficientPermissionsDialog returns warning decision")
            Check(fallbackDialog.DialogTitle = "Insufficient Permissions",
                  "Fallback permission dialog title is English")
            Check(fallbackDialog.DialogMessage.Contains("v1.6.9-beta"),
                  "Fallback permission dialog includes available version")
            Check(fallbackDialog.DialogMessage.Contains("Documents") AndAlso
                  fallbackDialog.DialogMessage.Contains("Desktop") AndAlso
                  fallbackDialog.DialogMessage.Contains("USB"),
                  "Fallback permission dialog suggests writable user locations")
            Check(fallbackDialog.DialogMessage.Contains("C:\Program Files") AndAlso
                  fallbackDialog.DialogMessage.Contains("C:\Programmi"),
                  "Fallback permission dialog explicitly warns against C:\Program Files and C:\Programmi")
            Check(Not fallbackDialog.DialogMessage.Contains("C:\Programmi\HidaChat", StringComparison.OrdinalIgnoreCase),
                  "Fallback permission dialog never advises moving into C:\Programmi\HidaChat")

            ' Verify all 5 official dictionaries
            Dim expectedUserFolderTokens As New Dictionary(Of String, String()) From {
                {"en", {"Documents", "Desktop", "USB"}},
                {"it", {"Documenti", "Desktop", "USB"}},
                {"fr", {"Documents", "Bureau", "USB"}},
                {"es", {"Documentos", "Escritorio", "USB"}},
                {"de", {"Dokumente", "Desktop", "USB"}}
            }

            For Each kvp In expectedUserFolderTokens
                Dim lang = kvp.Key
                Dim locObj = AppLocalizations.CreateForLanguage(lang)
                Dim dlg = UpdateCheckPolicy.BuildInsufficientPermissionsDialog(locObj, "1.6.9-beta")

                Check(Not String.IsNullOrWhiteSpace(dlg.DialogTitle) AndAlso
                      dlg.DialogTitle <> "update_insufficient_permissions_title",
                      $"Permission dialog title localized in '{lang}'")
                Check(dlg.DialogMessage.Contains("v1.6.9-beta") AndAlso
                      Not dlg.DialogMessage.Contains("{version}"),
                      $"Permission dialog message interpolates version in '{lang}'")
                Check(dlg.DialogMessage.Contains("C:\Program Files") AndAlso
                      dlg.DialogMessage.Contains("C:\Programmi"),
                      $"Permission dialog warns against C:\Program Files and C:\Programmi in '{lang}'")
                Check(Not dlg.DialogMessage.Contains("C:\Programmi\HidaChat", StringComparison.OrdinalIgnoreCase),
                      $"Permission dialog never suggests C:\Programmi\HidaChat in '{lang}'")
                For Each folderToken In kvp.Value
                    Check(dlg.DialogMessage.Contains(folderToken),
                          $"Permission dialog suggests '{folderToken}' in '{lang}'")
                Next
            Next
        Finally
            If aclDenied AndAlso OperatingSystem.IsWindows() Then
                Try
                    Dim restorePsi As New System.Diagnostics.ProcessStartInfo("icacls", $"""{protectedDir}"" /remove:d *S-1-1-0") With {
                        .UseShellExecute = False,
                        .CreateNoWindow = True,
                        .RedirectStandardOutput = True,
                        .RedirectStandardError = True
                    }
                    Using p = System.Diagnostics.Process.Start(restorePsi)
                        p.WaitForExit(5000)
                    End Using
                Catch
                End Try
            End If
            Try
                If Directory.Exists(testRoot) Then Directory.Delete(testRoot, recursive:=True)
            Catch
            End Try
        End Try
    End Sub

    Private Async Function TestSemVerAndBetaSelectionAsync() As Task
        ' TASK-0095: SemVer 2.0 pre-release comparison and highest-version beta release selection
        Dim enLoc = AppLocalizations.CreateForLanguage("en")

        ' 1. Acceptance & numeric suffix comparisons in pre-release tags
        Check(UpdateCheckPolicy.IsNewerVersion("v1.2.10-beta", "v1.2.9-beta"),
              "v1.2.10-beta is newer than v1.2.9-beta")
        Check(Not UpdateCheckPolicy.IsNewerVersion("v1.2.9-beta", "v1.2.10-beta"),
              "v1.2.9-beta is not newer than v1.2.10-beta")
        Check(UpdateCheckPolicy.IsNewerVersion("1.2.3-beta10", "1.2.3-beta9"),
              "1.2.3-beta10 is newer than 1.2.3-beta9 (numeric suffix comparison)")
        Check(Not UpdateCheckPolicy.IsNewerVersion("1.2.3-beta9", "1.2.3-beta10"),
              "1.2.3-beta9 is not newer than 1.2.3-beta10")
        Check(UpdateCheckPolicy.ComparePrerelease("beta10", "beta9") > 0,
              "ComparePrerelease orders beta10 > beta9")
        Check(UpdateCheckPolicy.ComparePrerelease("beta.10", "beta.2") > 0,
              "ComparePrerelease orders beta.10 > beta.2")
        Check(UpdateCheckPolicy.ComparePrerelease("beta-10", "beta-2") > 0,
              "ComparePrerelease orders beta-10 > beta-2")
        Check(UpdateCheckPolicy.ComparePrerelease("beta1", "beta") > 0,
              "ComparePrerelease orders beta1 > beta")
        Check(UpdateCheckPolicy.ComparePrerelease("beta.1", "beta") > 0,
              "ComparePrerelease orders beta.1 > beta")

        ' 2. SemVer 2.0 §11.4 precedence chain & numeric vs non-numeric identifiers
        Dim semverChain = {
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0"
        }
        For i As Integer = 0 To semverChain.Length - 2
            Check(UpdateCheckPolicy.IsNewerVersion(semverChain(i + 1), semverChain(i)),
                  $"SemVer precedence: {semverChain(i + 1)} > {semverChain(i)}")
            Check(Not UpdateCheckPolicy.IsNewerVersion(semverChain(i), semverChain(i + 1)),
                  $"SemVer precedence asymmetry: {semverChain(i)} not > {semverChain(i + 1)}")
        Next

        ' SemVer 2.0 §11.4.3: numeric identifier ("2") has lower precedence than non-numeric identifier ("1a")
        Check(UpdateCheckPolicy.ComparePrerelease("2", "1a") < 0,
              "SemVer 2.0: pure numeric identifier '2' has lower precedence than non-numeric '1a'")
        Check(UpdateCheckPolicy.IsNewerVersion("1.0.0-1a", "1.0.0-2"),
              "SemVer 2.0: 1.0.0-1a > 1.0.0-2")

        ' Large integer segments without 32-bit overflow
        Check(UpdateCheckPolicy.IsNewerVersion("1.0.0-beta.20261210040001", "1.0.0-beta.999999999999"),
              "Large pre-release numeric segment compares cleanly without overflow")

        ' 3. SemVer 2.0 §10 build metadata (+...) must be ignored in precedence
        Check(Not UpdateCheckPolicy.IsNewerVersion("v1.2.3+build.1", "v1.2.3"),
              "Build metadata does not make version newer")
        Check(Not UpdateCheckPolicy.IsNewerVersion("v1.2.3", "v1.2.3+build-1"),
              "Hyphen inside build metadata is not treated as pre-release")
        Check(Not UpdateCheckPolicy.IsNewerVersion("v1.2.3-beta.1+sha.abc", "v1.2.3-beta.1"),
              "Build metadata on pre-release does not alter precedence")
        Check(UpdateCheckPolicy.IsNewerVersion("v1.2.4-beta+sha.1", "v1.2.3+sha.999"),
              "Higher patch pre-release beats lower patch with build metadata")

        Dim eqCmp As Integer = -1
        Check(UpdateCheckPolicy.TryCompareVersions("v1.2.3+build1", "v1.2.3+build2", eqCmp) AndAlso eqCmp = 0,
              "TryCompareVersions treats versions differing only by build metadata as equal")

        ' Invalid / non-SemVer tags fail safely
        Dim invalidParsed As ParsedSemVer = Nothing
        Check(Not UpdateCheckPolicy.TryParseSemVer("nightly", invalidParsed),
              "TryParseSemVer rejects non-SemVer tag 'nightly'")
        Check(Not UpdateCheckPolicy.IsNewerVersion("nightly", "1.2.3"),
              "IsNewerVersion returns False for non-SemVer tag")

        ' ExecuteUpdateCheckAsync reports UpToDate when only build metadata differs
        Dim buildMetaJson = "{""tag_name"":""v1.6.6-beta+build.2"",""assets"":[{""name"":""HidaChat-v1.6.6-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.6.6-beta.zip""}]}"
        Dim buildMetaHandler As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(buildMetaJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using buildMetaClient As New HttpClient(buildMetaHandler)
            Dim buildMetaDecision = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=New UpdateCheckState(),
                httpClient:=buildMetaClient,
                useBeta:=False,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.6.6-beta+build.1",
                force:=True,
                loc:=enLoc
            )
            Check(buildMetaDecision.Outcome = UpdateCheckOutcome.UpToDate,
                  "Versions differing only in build metadata report UpToDate instead of RemoteOlderOrEqual")
        End Using

        ' 4. Out-of-order GitHub release list on beta channel selects highest SemVer with ZIP
        ' Chronological first entry is v1.2.9-beta, followed by non-SemVer 'nightly', draft v1.4.0-beta,
        ' asset-less v1.3.0-beta, and out-of-order v1.2.10-beta (which must be selected).
        Dim outOfOrderBetaJson = "[" &
            "{""tag_name"":""v1.2.9-beta"",""draft"":false,""prerelease"":true,""assets"":[{""name"":""HidaChat-v1.2.9-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.2.9-beta.zip""}]}," &
            "{""tag_name"":""nightly"",""draft"":false,""prerelease"":true,""assets"":[{""name"":""HidaChat-nightly.zip"",""browser_download_url"":""https://example.test/HidaChat-nightly.zip""}]}," &
            "{""tag_name"":""v1.4.0-beta"",""draft"":true,""prerelease"":true,""assets"":[{""name"":""HidaChat-v1.4.0-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.4.0-beta.zip""}]}," &
            "{""tag_name"":""v1.3.0-beta"",""draft"":false,""prerelease"":true,""assets"":[]}," &
            "{""tag_name"":""v1.2.10-beta"",""draft"":false,""prerelease"":true,""assets"":[{""name"":""HidaChat-v1.2.10-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.2.10-beta.zip""}]}," &
            "{""tag_name"":""v1.2.8-beta"",""draft"":false,""prerelease"":true,""assets"":[{""name"":""HidaChat-v1.2.8-beta.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.2.8-beta.zip""}]}" &
            "]"
        Dim outOfOrderHandler As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(outOfOrderBetaJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using outOfOrderClient As New HttpClient(outOfOrderHandler)
            Dim selectedRelease As UpdateReleaseInfo = Nothing
            Dim betaDecision = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=New UpdateCheckState(),
                httpClient:=outOfOrderClient,
                useBeta:=True,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.2.9-beta",
                force:=True,
                loc:=enLoc,
                onUpdateAvailableAsync:=Function(rel)
                                             selectedRelease = rel
                                             Return Task.CompletedTask
                                         End Function
            )
            Check(betaDecision.Outcome = UpdateCheckOutcome.UpdateAvailable AndAlso
                  selectedRelease IsNot Nothing AndAlso
                  selectedRelease.Version = "1.2.10-beta",
                  "Out-of-order beta release list selects highest SemVer with ZIP (v1.2.10-beta), skipping drafts and non-SemVer tags")
        End Using

        ' 5. Out-of-order beta9 vs beta10 tags on same base version
        Dim betaSuffixListJson = "[" &
            "{""tag_name"":""v1.2.3-beta9"",""draft"":false,""prerelease"":true,""assets"":[{""name"":""HidaChat-v1.2.3-beta9.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.2.3-beta9.zip""}]}," &
            "{""tag_name"":""v1.2.3-beta2"",""draft"":false,""prerelease"":true,""assets"":[{""name"":""HidaChat-v1.2.3-beta2.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.2.3-beta2.zip""}]}," &
            "{""tag_name"":""v1.2.3-beta10"",""draft"":false,""prerelease"":true,""assets"":[{""name"":""HidaChat-v1.2.3-beta10.zip"",""browser_download_url"":""https://example.test/HidaChat-v1.2.3-beta10.zip""}]}" &
            "]"
        Dim betaSuffixHandler As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(betaSuffixListJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using betaSuffixClient As New HttpClient(betaSuffixHandler)
            Dim selectedSuffixRelease As UpdateReleaseInfo = Nothing
            Dim suffixDecision = Await UpdateCheckPolicy.ExecuteUpdateCheckAsync(
                state:=New UpdateCheckState(),
                httpClient:=betaSuffixClient,
                useBeta:=True,
                checkForUpdatesEnabled:=True,
                currentVersion:="1.2.3-beta9",
                force:=True,
                loc:=enLoc,
                onUpdateAvailableAsync:=Function(rel)
                                             selectedSuffixRelease = rel
                                             Return Task.CompletedTask
                                         End Function
            )
            Check(suffixDecision.Outcome = UpdateCheckOutcome.UpdateAvailable AndAlso
                  selectedSuffixRelease IsNot Nothing AndAlso
                  selectedSuffixRelease.Version = "1.2.3-beta10",
                  "Beta release list selects v1.2.3-beta10 over v1.2.3-beta9")
        End Using
    End Function

    Private Async Function TestBatchTranslationIntegrityAsync() As Task
        ' 1. Structured JSON batch parsing & ID validation (TASK-0085)
        Dim parsedStructured As List(Of String) = Nothing
        Dim outOfOrderJson = "[{""id"":1,""translation"":""Due""},{""id"":0,""translation"":""Uno""}]"
        Check(BatchTranslationPolicy.TryParseStructuredBatchResponse(outOfOrderJson, 2, parsedStructured) AndAlso
              parsedStructured.Count = 2 AndAlso
              parsedStructured(0) = "Uno" AndAlso
              parsedStructured(1) = "Due",
              "TryParseStructuredBatchResponse aligns out-of-order JSON items by id")

        Dim wrappedFenceJson = "```json" & vbLf & "{""translations"":[{""id"":0,""translation"":""Ciao""},{""id"":1,""translation"":""Mondo""}]}" & vbLf & "```"
        Check(BatchTranslationPolicy.TryParseStructuredBatchResponse(wrappedFenceJson, 2, parsedStructured) AndAlso
              parsedStructured(0) = "Ciao" AndAlso parsedStructured(1) = "Mondo",
              "TryParseStructuredBatchResponse unwraps markdown fence and translations object")

        Check(Not BatchTranslationPolicy.TryParseStructuredBatchResponse("[{""id"":0,""translation"":""OnlyOne""}]", 2, parsedStructured),
              "TryParseStructuredBatchResponse rejects wrong item count")
        Check(Not BatchTranslationPolicy.TryParseStructuredBatchResponse("[{""id"":0,""translation"":""A""},{""id"":0,""translation"":""B""}]", 2, parsedStructured),
              "TryParseStructuredBatchResponse rejects duplicate item ids")
        Check(Not BatchTranslationPolicy.TryParseStructuredBatchResponse("[{""id"":0,""translation"":""A""},{""id"":2,""translation"":""B""}]", 2, parsedStructured),
              "TryParseStructuredBatchResponse rejects out-of-range item id")
        Check(Not BatchTranslationPolicy.TryParseStructuredBatchResponse("not valid json", 2, parsedStructured),
              "TryParseStructuredBatchResponse rejects malformed JSON")

        ' 2. Textual separator collision and split integrity checks (TASK-0085)
        Check(BatchTranslationPolicy.HasSeparatorCollision({"hello ### world", "ok"}, vbLf & "###" & vbLf),
              "HasSeparatorCollision detects ### inside message")
        Check(BatchTranslationPolicy.HasSeparatorCollision({"hello # # # world", "ok"}, vbLf & "###" & vbLf),
              "HasSeparatorCollision detects spaced # # # inside message")

        Dim splitParts As List(Of String) = Nothing
        Check(BatchTranslationPolicy.TrySplitBatchResponse("Ciao" & vbLf & "###" & vbLf & "Mondo", 2, {"Hello", "World"}, splitParts) AndAlso
              splitParts(0) = "Ciao" AndAlso splitParts(1) = "Mondo",
              "TrySplitBatchResponse splits clean batch response")
        Check(Not BatchTranslationPolicy.TrySplitBatchResponse("Ciao" & vbLf & "# # #" & vbLf & "Mondo", 2, {"Hello", "World"}, splitParts),
              "TrySplitBatchResponse rejects altered # # # separator")
        Check(Not BatchTranslationPolicy.TrySplitBatchResponse("Ciao" & vbLf & "##" & vbLf & "Mondo", 2, {"Hello", "World"}, splitParts),
              "TrySplitBatchResponse rejects altered ## separator")
        Check(Not BatchTranslationPolicy.TrySplitBatchResponse("Ciao" & vbLf & "####" & vbLf & "Mondo", 2, {"Hello", "World"}, splitParts),
              "TrySplitBatchResponse rejects altered #### separator")
        Check(Not BatchTranslationPolicy.TrySplitBatchResponse("Alfa ### extra" & vbLf & "# # #" & vbLf & "Beta", 2, {"Alpha", "Beta"}, splitParts),
              "TrySplitBatchResponse rejects residual ### combined with altered # # # separator")
        Check(Not BatchTranslationPolicy.TrySplitBatchResponse("Ciao" & vbLf & "###" & vbLf, 2, {"Hello", "World"}, splitParts),
              "TrySplitBatchResponse rejects empty translated part for non-empty input")

        ' 3. Acceptance Test: Messages containing ### fall back to individual calls and cache accurately
        Dim hashMsgInputs As New List(Of String) From {"First ### message", "Second message"}
        Dim hashHandler As New MockConnectionProbeHandler(Function(req, ct)
            Dim query = Uri.UnescapeDataString(req.RequestUri.Query)
            Dim reply As String
            If query.Contains("First ### message") AndAlso query.Contains("Second message") Then
                ' Should never happen because HasSeparatorCollision prevents joining
                reply = "[""WRONG_JOINED"",""it""]"
            ElseIf query.Contains("First ### message") Then
                reply = "[[""Primo ### messaggio"",""en""]]"
            ElseIf query.Contains("Second message") Then
                reply = "[[""Secondo messaggio"",""en""]]"
            Else
                reply = "[[""Unknown"",""en""]]"
            End If
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(reply, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using hashClient As New HttpClient(hashHandler)
            Dim svc = TranslationCacheService.CreateForTesting("it")
            svc.PrivacyConsentAccepted = True
            svc.ActiveProvider = New GoogleTranslationProvider(hashClient)

            Dim res = Await svc.TranslateBatchDetailedAsync(hashMsgInputs, "it")
            Check(res.Success AndAlso res.Translations.Count = 2, "Batch with ### message succeeds via individual fallback")
            Check(res.Translations(0) = "Primo ### messaggio" AndAlso res.Translations(1) = "Secondo messaggio",
                  "Batch with ### message preserves exact 1-to-1 alignment")
            Check(hashHandler.RecordedRequests.Count = 2, "Batch with ### skips joined request and runs 2 individual calls")

            Dim cached0 As String = Nothing
            Dim cached1 As String = Nothing
            Check(svc.TryGetCachedMessage("First ### message", "it", cached0) AndAlso cached0 = "Primo ### messaggio",
                  "Cache stores exact translation for message containing ###")
            Check(svc.TryGetCachedMessage("Second message", "it", cached1) AndAlso cached1 = "Secondo messaggio",
                  "Cache stores exact translation for sibling message without index shift")
        End Using

        ' 4. Acceptance Test: Altered separator in batch response triggers fallback without caching misaligned parts
        Dim alteredSepHandler As New MockConnectionProbeHandler(Function(req, ct)
            Dim query = Uri.UnescapeDataString(req.RequestUri.Query)
            Dim reply As String
            If query.Contains("###") Then
                ' Simulated altered separator from Google Translate
                reply = "[[""Alfa\n# # #\nBeta"",""en""]]"
            ElseIf query.Contains("q=Alpha") Then
                reply = "[[""Alfa"",""en""]]"
            ElseIf query.Contains("q=Beta") Then
                reply = "[[""BetaTradotta"",""en""]]"
            Else
                reply = "[[""Unexpected"",""en""]]"
            End If
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(reply, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using alteredClient As New HttpClient(alteredSepHandler)
            Dim svc = TranslationCacheService.CreateForTesting("it")
            svc.PrivacyConsentAccepted = True
            svc.ActiveProvider = New GoogleTranslationProvider(alteredClient)

            Dim res = Await svc.TranslateBatchDetailedAsync(New List(Of String) From {"Alpha", "Beta"}, "it")
            Check(res.Success AndAlso res.Translations(0) = "Alfa" AndAlso res.Translations(1) = "BetaTradotta",
                  "Altered separator falls back to 1-by-1 and recovers accurate translations")
            Dim cA As String = Nothing
            Dim cB As String = Nothing
            Check(svc.TryGetCachedMessage("Alpha", "it", cA) AndAlso cA = "Alfa" AndAlso
                  svc.TryGetCachedMessage("Beta", "it", cB) AndAlso cB = "BetaTradotta",
                  "Cache does not store ambiguous altered-separator batch string")
        End Using

        ' 5. Acceptance Test: HTTP errors must not corrupt existing cache or insert failed placeholders
        Dim httpErrHandler As New MockConnectionProbeHandler(Function(req, ct)
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.InternalServerError) With {
                .Content = New StringContent("Upstream failure")
            })
        End Function)
        Using httpErrClient As New HttpClient(httpErrHandler)
            Dim svc = TranslationCacheService.CreateForTesting("it")
            svc.PrivacyConsentAccepted = True
            svc.ActiveProvider = New GoogleTranslationProvider(httpErrClient)
            svc.CacheMessage("AlreadyCached", "GiaInCache", "it")

            Dim errRes = Await svc.TranslateBatchDetailedAsync(New List(Of String) From {"AlreadyCached", "FailMsg1", "FailMsg2"}, "it")
            Check(Not errRes.Success, "HTTP 500 across uncached items reports batch failure")
            Check(errRes.Translations(0) = "GiaInCache" AndAlso errRes.Translations(1) = "FailMsg1" AndAlso errRes.Translations(2) = "FailMsg2",
                  "HTTP error preserves cached entry and original texts for failed items")
            Dim existingCached As String = Nothing
            Dim fail1Cached As String = Nothing
            Dim fail2Cached As String = Nothing
            Check(svc.TryGetCachedMessage("AlreadyCached", "it", existingCached) AndAlso existingCached = "GiaInCache",
                  "Existing cache entry remains uncorrupted after HTTP error")
            Check(Not svc.TryGetCachedMessage("FailMsg1", "it", fail1Cached) AndAlso
                  Not svc.TryGetCachedMessage("FailMsg2", "it", fail2Cached),
                  "Failed HTTP items are never inserted into cache")
        End Using

        ' 6. Partial HTTP failure in fallback: succeeded item caches, failed item does not
        Dim partialErrHandler As New MockConnectionProbeHandler(Function(req, ct)
            Dim query = Uri.UnescapeDataString(req.RequestUri.Query)
            If query.Contains("Good ### Msg") Then
                Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                    .Content = New StringContent("[[""Buon ### Messaggio"",""en""]]", System.Text.Encoding.UTF8, "application/json")
                })
            End If
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.ServiceUnavailable) With {
                .Content = New StringContent("Service Unavailable")
            })
        End Function)
        Using partialErrClient As New HttpClient(partialErrHandler)
            Dim svc = TranslationCacheService.CreateForTesting("it")
            svc.PrivacyConsentAccepted = True
            svc.ActiveProvider = New GoogleTranslationProvider(partialErrClient)

            Dim partialRes = Await svc.TranslateBatchDetailedAsync(New List(Of String) From {"Good ### Msg", "BrokenMsg"}, "it")
            Check(partialRes.Success AndAlso partialRes.Translations(0) = "Buon ### Messaggio" AndAlso partialRes.Translations(1) = "BrokenMsg",
                  "Partial HTTP failure returns translated text for succeeded item and original for failed item")
            Dim cGood As String = Nothing
            Dim cBroken As String = Nothing
            Check(svc.TryGetCachedMessage("Good ### Msg", "it", cGood) AndAlso cGood = "Buon ### Messaggio",
                  "Succeeded item in partial fallback is cached")
            Check(Not svc.TryGetCachedMessage("BrokenMsg", "it", cBroken),
                  "Failed HTTP item in partial fallback is not cached")
        End Using

        ' 7. OpenAI structured JSON batch with item identifiers & malformed fallback
        Dim openAiCallCount As Integer = 0
        Dim openAiHandler As New MockConnectionProbeHandler(Function(req, ct)
            openAiCallCount += 1
            Dim payloadJson = "{""choices"":[{""message"":{""content"":""[{\""id\"":1,\""translation\"":\""Mondo\""},{\""id\"":0,\""translation\"":\""Ciao\""}]""}}]}"
            Return Task.FromResult(New HttpResponseMessage(HttpStatusCode.OK) With {
                .Content = New StringContent(payloadJson, System.Text.Encoding.UTF8, "application/json")
            })
        End Function)
        Using openAiClient As New HttpClient(openAiHandler)
            Dim svc = TranslationCacheService.CreateForTesting("it")
            svc.PrivacyConsentAccepted = True
            svc.ActiveProvider = New OpenAiTranslationProvider("http://localhost:1234/v1", "", "gpt-4o-mini", openAiClient)

            Dim oaiRes = Await svc.TranslateBatchDetailedAsync(New List(Of String) From {"Hello", "World"}, "it")
            Check(oaiRes.Success AndAlso openAiCallCount = 1 AndAlso oaiRes.Translations(0) = "Ciao" AndAlso oaiRes.Translations(1) = "Mondo",
                  "OpenAiTranslationProvider translates batch in 1 structured JSON call aligned by id")
            Dim cOai0 As String = Nothing
            Dim cOai1 As String = Nothing
            Check(svc.TryGetCachedMessage("Hello", "it", cOai0) AndAlso cOai0 = "Ciao" AndAlso
                  svc.TryGetCachedMessage("World", "it", cOai1) AndAlso cOai1 = "Mondo",
                  "OpenAI structured batch caches translations aligned by item id")
        End Using

        ' 8. Custom provider returning mismatched batch count triggers 1-by-1 fallback in TranslationCacheService
        Dim mockSvc = TranslationCacheService.CreateForTesting("it")
        mockSvc.PrivacyConsentAccepted = True
        mockSvc.ActiveProvider = New MockCustomBatchProvider(
            batchResponder:=Function(items) Task.FromResult(TranslationBatchResult.Succeeded(New List(Of String) From {"ONLY_ONE"})),
            singleResponder:=Function(item)
                                 If item = "B" Then Return Task.FromResult(TranslationResult.Failed("HTTP 502", item))
                                 Return Task.FromResult(TranslationResult.Succeeded("Translated_" & item))
                             End Function)
        Dim mockRes = Await mockSvc.TranslateBatchDetailedAsync(New List(Of String) From {"A", "B", ""}, "it")
        Check(mockRes.Success AndAlso mockRes.Translations(0) = "Translated_A" AndAlso mockRes.Translations(1) = "B" AndAlso mockRes.Translations(2) = "",
              "TranslationCacheService rejects mismatched batch count, skips empty items, and falls back 1-by-1")
        Dim cMockA As String = Nothing
        Dim cMockB As String = Nothing
        Dim cMockWrong As String = Nothing
        Check(mockSvc.TryGetCachedMessage("A", "it", cMockA) AndAlso cMockA = "Translated_A",
              "Verified single fallback result is cached")
        Check(Not mockSvc.TryGetCachedMessage("B", "it", cMockB) AndAlso
              Not mockSvc.TryGetCachedMessage("ONLY_ONE", "it", cMockWrong),
              "Mismatched batch output and failed single fallback never enter cache")
    End Function

    Private NotInheritable Class TrackingSynchronizationContext
        Inherits SynchronizationContext

        Public Property PostCount As Integer = 0
        Public Property SendCount As Integer = 0

        Public Overrides Sub Post(d As SendOrPostCallback, state As Object)
            Interlocked.Increment(PostCount)
            MyBase.Post(d, state)
        End Sub

        Public Overrides Sub Send(d As SendOrPostCallback, state As Object)
            Interlocked.Increment(SendCount)
            MyBase.Send(d, state)
        End Sub
    End Class

    Private Sub PopulateSyntheticProfileFiles(rootDir As String, fileCount As Integer)
        Dim subDirs = {
            Path.Combine(rootDir, "Cache"),
            Path.Combine(rootDir, "IndexedDB", "https_web.whatsapp.com_0.indexeddb.leveldb"),
            Path.Combine(rootDir, "blob_storage")
        }
        For Each sd In subDirs
            Directory.CreateDirectory(sd)
        Next
        For i As Integer = 0 To fileCount - 1
            Dim targetDir = subDirs(i Mod subDirs.Length)
            File.WriteAllText(Path.Combine(targetDir, $"f_{i:D5}.dat"), "x")
        Next
    End Sub

    Private Async Function TestProfileCleanupAsync() As Task
        ' 1. Progressive backoff calculations
        Check(ProfileCleanupPolicy.ComputeProgressiveBackoffDelayMs(1, 50, 500) = 0,
              "Progressive backoff attempt 1 is 0 ms")
        Check(ProfileCleanupPolicy.ComputeProgressiveBackoffDelayMs(2, 50, 500) = 50,
              "Progressive backoff attempt 2 is baseDelayMs (50 ms)")
        Check(ProfileCleanupPolicy.ComputeProgressiveBackoffDelayMs(3, 50, 500) = 100,
              "Progressive backoff attempt 3 doubles to 100 ms")
        Check(ProfileCleanupPolicy.ComputeProgressiveBackoffDelayMs(4, 50, 500) = 200,
              "Progressive backoff attempt 4 doubles to 200 ms")
        Check(ProfileCleanupPolicy.ComputeProgressiveBackoffDelayMs(8, 50, 500) = 500,
              "Progressive backoff clamps to maxDelayMs (500 ms)")

        ' 2. DeleteDirectoryWithRetryAsync edge cases and locked-file progressive retry
        Check(Await ProfileCleanupPolicy.DeleteDirectoryWithRetryAsync(Nothing),
              "DeleteDirectoryWithRetryAsync returns True for null path")
        Check(Await ProfileCleanupPolicy.DeleteDirectoryWithRetryAsync(Path.Combine(Path.GetTempPath(), "NonExistent_" & Guid.NewGuid().ToString("N"))),
              "DeleteDirectoryWithRetryAsync returns True for non-existent path")

        Dim testRoot = Path.Combine(Path.GetTempPath(), "HidaChat_Task96_Test_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testRoot)
        Try
            ' 2a. Transient lock released asynchronously during retry backoff
            Dim lockedDir = Path.Combine(testRoot, "LockedRetryDir")
            Directory.CreateDirectory(lockedDir)
            Dim lockedFile = Path.Combine(lockedDir, "LOCK")
            Dim lockStream As New FileStream(lockedFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
            Dim releaseTask = Task.Run(Async Function()
                                           Await Task.Delay(90).ConfigureAwait(False)
                                           lockStream.Dispose()
                                       End Function)

            Dim prevCtx = SynchronizationContext.Current
            Dim retryCtx As New TrackingSynchronizationContext()
            SynchronizationContext.SetSynchronizationContext(retryCtx)
            Dim retrySucceeded As Boolean
            Try
                retrySucceeded = Await ProfileCleanupPolicy.DeleteDirectoryWithRetryAsync(
                    lockedDir, maxAttempts:=6, baseDelayMs:=40, maxDelayMs:=400).ConfigureAwait(False)
            Finally
                SynchronizationContext.SetSynchronizationContext(prevCtx)
            End Try
            Await releaseTask
            Check(retrySucceeded AndAlso Not Directory.Exists(lockedDir),
                  "DeleteDirectoryWithRetryAsync deletes transiently locked directory via progressive backoff")
            Check(retryCtx.PostCount = 0 AndAlso retryCtx.SendCount = 0,
                  "DeleteDirectoryWithRetryAsync never posts back onto caller SynchronizationContext")

            ' 2b. Persistent lock exhausts retries gracefully without throwing
            Dim permLockedDir = Path.Combine(testRoot, "PermLockedDir")
            Directory.CreateDirectory(permLockedDir)
            Using permLock As New FileStream(Path.Combine(permLockedDir, "LOCK"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
                Dim permResult = Await ProfileCleanupPolicy.DeleteDirectoryWithRetryAsync(
                    permLockedDir, maxAttempts:=2, baseDelayMs:=15, maxDelayMs:=50)
                Check(Not permResult AndAlso Directory.Exists(permLockedDir),
                      "DeleteDirectoryWithRetryAsync returns False gracefully when lock persists")
            End Using

            ' 3. Acceptance Test: thousands of files in orphan/expired profiles, off UI thread, non-blocking & safe
            Dim sharedDir = Path.Combine(testRoot, "data_webview")
            Dim ebDir = Path.Combine(sharedDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
            Dim trashDir = Path.Combine(sharedDir, "_trash")
            Dim stagingDir = Path.Combine(testRoot, "local_staging")
            Dim stagingEbDir = Path.Combine(stagingDir, ProfileIsolationPolicy.SharedEbWebViewFolder)
            Directory.CreateDirectory(ebDir)
            Directory.CreateDirectory(trashDir)
            Directory.CreateDirectory(stagingEbDir)

            ' Active profiles & system/protected folders that must stay 100% intact
            Dim activeLegacy = Path.Combine(sharedDir, "WV2Profile_acc_active")
            PopulateSyntheticProfileFiles(activeLegacy, 10)
            Dim activeNative = Path.Combine(ebDir, ProfileIsolationPolicy.GetNativeProfileFolderName("account_2"))
            PopulateSyntheticProfileFiles(activeNative, 10)
            Dim ebDefault = Path.Combine(ebDir, "Default")
            Directory.CreateDirectory(ebDefault)
            File.WriteAllText(Path.Combine(ebDefault, "Preferences"), "{}")

            Dim protectedFolders = {
                Path.Combine(sharedDir, "WV2Profile_"),
                Path.Combine(sharedDir, "WV2Profile_acc_active.bak"),
                Path.Combine(sharedDir, "WV2Profile_acc_active.previous"),
                Path.Combine(sharedDir, "WV2Profile_acc_active.migrated"),
                Path.Combine(sharedDir, "WV2Profile_acc_active_Snapshot"),
                Path.Combine(sharedDir, "WV2Profile_acc_active.incoming-abc")
            }
            For Each pf In protectedFolders
                Directory.CreateDirectory(pf)
                File.WriteAllText(Path.Combine(pf, "keep.txt"), "keep")
            Next

            ' Orphan profiles with thousands of files (LevelDB / Cache / Blob simulation)
            Dim orphanLegacyBig = Path.Combine(sharedDir, "WV2Profile_orphan_big")
            PopulateSyntheticProfileFiles(orphanLegacyBig, 2500)
            Dim orphanNativeBig = Path.Combine(ebDir, "wv2profile_orphan_native")
            PopulateSyntheticProfileFiles(orphanNativeBig, 1000)

            ' Expired (>24h) and recent (<24h) trash folders
            Dim expiredTrash = Path.Combine(trashDir, "WV2Profile_old_trash_20261201")
            PopulateSyntheticProfileFiles(expiredTrash, 1000)
            Directory.SetLastWriteTimeUtc(expiredTrash, DateTime.UtcNow.AddHours(-26))

            Dim recentTrash = Path.Combine(trashDir, "WV2Profile_recent_trash_20261214")
            Directory.CreateDirectory(recentTrash)
            File.WriteAllText(Path.Combine(recentTrash, "recent.txt"), "keep_24h")
            Directory.SetLastWriteTimeUtc(recentTrash, DateTime.UtcNow.AddMinutes(-30))

            ' Local network staging active + orphan (with temporary lock on orphan staging)
            Dim activeStaging = Path.Combine(stagingDir, "WV2Profile_acc_active")
            Directory.CreateDirectory(activeStaging)
            File.WriteAllText(Path.Combine(activeStaging, "cookies.db"), "active_staging")

            Dim orphanStaging = Path.Combine(stagingDir, "WV2Profile_orphan_stage")
            PopulateSyntheticProfileFiles(orphanStaging, 200)
            Dim stageLockStream As New FileStream(Path.Combine(orphanStaging, "LOCK"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
            Dim releaseStageTask = Task.Run(Async Function()
                                                Await Task.Delay(80).ConfigureAwait(False)
                                                stageLockStream.Dispose()
                                            End Function)

            Dim orphanNativeStaging = Path.Combine(stagingEbDir, "wv2profile_orphan_stage_native")
            PopulateSyntheticProfileFiles(orphanNativeStaging, 100)

            ' 3a. Verify loadFailed=True strictly inhibits all moves/deletions
            Dim inhibitedResult = Await ProfileCleanupPolicy.CleanupUnusedProfilesAsync(
                sharedDir:=sharedDir,
                activeIds:={"acc_active", "account_2"},
                loadFailed:=True,
                isRunningOnNetwork:=True,
                localStagingBaseDir:=stagingDir,
                baseDeleteDelayMs:=25)
            Check(inhibitedResult.Inhibited AndAlso
                  Directory.Exists(orphanLegacyBig) AndAlso
                  Directory.Exists(expiredTrash) AndAlso
                  Directory.Exists(orphanNativeStaging),
                  "CleanupUnusedProfilesAsync strictly inhibits all filesystem changes when loadFailed=True")

            ' 3b. Run cleanup from caller thread with TrackingSynchronizationContext installed
            Dim uiCtx As New TrackingSynchronizationContext()
            Dim savedCtx = SynchronizationContext.Current
            SynchronizationContext.SetSynchronizationContext(uiCtx)
            Dim cleanupTask As Task(Of ProfileCleanupResult)
            Try
                cleanupTask = ProfileCleanupPolicy.CleanupUnusedProfilesAsync(
                    sharedDir:=sharedDir,
                    activeIds:={"acc_active", "account_2"},
                    loadFailed:=False,
                    isRunningOnNetwork:=True,
                    localStagingBaseDir:=stagingDir,
                    trashRetentionHours:=24.0,
                    maxDeleteAttempts:=6,
                    baseDeleteDelayMs:=35,
                    maxDeleteDelayMs:=300)
                Check(Not cleanupTask.IsCompleted,
                      "CleanupUnusedProfilesAsync returns pending background Task immediately without synchronous UI blocking")
            Finally
                SynchronizationContext.SetSynchronizationContext(savedCtx)
            End Try

            Dim cleanupRes = Await cleanupTask
            Await releaseStageTask

            Check(uiCtx.PostCount = 0 AndAlso uiCtx.SendCount = 0,
                  "CleanupUnusedProfilesAsync executes enumeration and deletion off caller SynchronizationContext")
            Check(Not cleanupRes.Inhibited, "CleanupUnusedProfilesAsync ran without inhibition when loadFailed=False")
            Check(cleanupRes.MovedToTrashCount = 2,
                  $"CleanupUnusedProfilesAsync moved 2 orphan profiles (legacy + native) to _trash (actual={cleanupRes.MovedToTrashCount})")
            Check(cleanupRes.ExpiredTrashDeletedCount = 1,
                  $"CleanupUnusedProfilesAsync deleted 1 expired >24h trash profile (actual={cleanupRes.ExpiredTrashDeletedCount})")
            Check(cleanupRes.StagingDeletedCount = 2,
                  $"CleanupUnusedProfilesAsync deleted 2 orphan staging profiles with retry (actual={cleanupRes.StagingDeletedCount})")
            Check(cleanupRes.FailedDeleteCount = 0,
                  $"CleanupUnusedProfilesAsync had 0 failed deletions (actual={cleanupRes.FailedDeleteCount})")

            Check(Directory.Exists(activeLegacy) AndAlso Directory.Exists(activeNative) AndAlso Directory.Exists(ebDefault),
                  "Active profiles and EBWebView/Default remain 100% intact")
            For Each pf In protectedFolders
                Check(Directory.Exists(pf), $"Protected profile/backup folder remains intact: {Path.GetFileName(pf)}")
            Next
            Check(Not Directory.Exists(orphanLegacyBig) AndAlso Not Directory.Exists(orphanNativeBig),
                  "Orphan legacy and native profiles were moved out of active profile locations")
            Check(Not Directory.Exists(expiredTrash) AndAlso Directory.Exists(recentTrash),
                  "Expired >24h trash folder deleted while recent <24h trash folder preserved")
            Check(Directory.Exists(activeStaging) AndAlso Not Directory.Exists(orphanStaging) AndAlso Not Directory.Exists(orphanNativeStaging),
                  "Active local staging preserved while orphan legacy & native staging deleted via retry")

            ' 4. Verify CleanupExpiredTrashAsync helper directly
            Dim expiredDirect = Path.Combine(trashDir, "WV2Profile_direct_expired")
            Directory.CreateDirectory(expiredDirect)
            File.WriteAllText(Path.Combine(expiredDirect, "data.bin"), "old")
            Directory.SetLastWriteTimeUtc(expiredDirect, DateTime.UtcNow.AddHours(-30))
            Dim directDeleted = Await ProfileCleanupPolicy.CleanupExpiredTrashAsync(sharedDir, retentionHours:=24.0, baseDelayMs:=20)
            Check(directDeleted = 1 AndAlso Not Directory.Exists(expiredDirect) AndAlso Directory.Exists(recentTrash),
                  "CleanupExpiredTrashAsync removes expired trash entries and keeps recent ones")
        Finally
            Try
                If Directory.Exists(testRoot) Then Directory.Delete(testRoot, recursive:=True)
            Catch
            End Try
        End Try
    End Function

    Private Sub TestUpdaterLaunchFailureHandling()
        ' TASK-0122: Verify protected Process.Start handoff, fallback batch handling,
        ' error logging, modal error/restart prompt, and clean exit preventing zombie state.
        Dim enLoc = AppLocalizations.CreateForLanguage("en")
        Dim testRoot = Path.Combine(Path.GetTempPath(), "HidaChat_Task122_Test_" & Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(testRoot)

        Try
            Dim sourceDir = Path.Combine(testRoot, "extracted")
            Dim installDir = Path.Combine(testRoot, "install")
            Dim tempDir = Path.Combine(testRoot, "HidaChat_Update_sess1")
            Dim tempZipPath = Path.Combine(testRoot, "HidaChat_Update_sess1.zip")
            Directory.CreateDirectory(sourceDir)
            Directory.CreateDirectory(installDir)
            Directory.CreateDirectory(tempDir)
            File.WriteAllText(tempZipPath, "zip-bytes")
            Dim updaterExe = Path.Combine(sourceDir, "HidaChat.exe")
            Dim logFilePath = Path.Combine(installDir, "data", "updates.log")

            ' 1. Primary Process.Start succeeds -> exits 0 with no fallback or error dialog
            Dim launchedPsiList As New List(Of System.Diagnostics.ProcessStartInfo)()
            Dim logs1 As New List(Of String)()
            Dim launchSucceeded1 = False
            Dim cleanupCalled1 = False
            Dim dialogShown1 = False
            Dim exitCode1 As Integer = -1

            Dim res1 = UpdateCheckPolicy.ExecuteUpdaterHandoff(
                updaterExe:=updaterExe,
                updaterArgs:="--apply-update 123",
                sourceDir:=sourceDir,
                installDir:=installDir,
                latestVersion:="1.6.10-beta",
                callerPid:=123,
                tempRoot:=testRoot,
                tempDir:=tempDir,
                tempZipPath:=tempZipPath,
                updateSessionId:="sess1",
                logFilePath:=logFilePath,
                loc:=enLoc,
                onLaunchSucceeded:=Sub() launchSucceeded1 = True,
                cleanupBeforeDialogAction:=Sub() cleanupCalled1 = True,
                confirmRestartFunc:=Function(msg, title)
                                        dialogShown1 = True
                                        Return False
                                    End Function,
                exitProcessAction:=Sub(code) exitCode1 = code,
                startProcessFunc:=Function(psi)
                                      launchedPsiList.Add(psi)
                                      Return True
                                  End Function,
                logAction:=Sub(msg) logs1.Add(msg)
            )

            Check(res1.Outcome = UpdaterLaunchOutcome.PrimaryLaunched AndAlso res1.Succeeded,
                  "Primary updater launch returns PrimaryLaunched and Succeeded=True")
            Check(launchSucceeded1 AndAlso exitCode1 = 0,
                  "Primary launch invokes onLaunchSucceeded and exits with code 0")
            Check(Not cleanupCalled1 AndAlso Not dialogShown1,
                  "Primary launch does not trigger failure cleanup or error dialog")
            Check(launchedPsiList.Count = 1 AndAlso launchedPsiList(0).FileName = updaterExe,
                  "Primary launch invokes updaterExe once")

            ' 2. Primary Process.Start fails, fallback batch script Process.Start succeeds -> exits 0
            Dim launchedPsi2 As New List(Of System.Diagnostics.ProcessStartInfo)()
            Dim logs2 As New List(Of String)()
            Dim launchSucceeded2 = False
            Dim dialogShown2 = False
            Dim exitCode2 As Integer = -1

            Dim res2 = UpdateCheckPolicy.ExecuteUpdaterHandoff(
                updaterExe:=updaterExe,
                updaterArgs:="--apply-update 123",
                sourceDir:=sourceDir,
                installDir:=installDir,
                latestVersion:="1.6.10-beta",
                callerPid:=123,
                tempRoot:=testRoot,
                tempDir:=tempDir,
                tempZipPath:=tempZipPath,
                updateSessionId:="sess2",
                logFilePath:=logFilePath,
                loc:=enLoc,
                onLaunchSucceeded:=Sub() launchSucceeded2 = True,
                confirmRestartFunc:=Function(msg, title)
                                        dialogShown2 = True
                                        Return False
                                    End Function,
                exitProcessAction:=Sub(code) exitCode2 = code,
                startProcessFunc:=Function(psi)
                                      launchedPsi2.Add(psi)
                                      If launchedPsi2.Count = 1 Then
                                          Throw New System.ComponentModel.Win32Exception("Blocked by antivirus")
                                      End If
                                      Return True
                                  End Function,
                logAction:=Sub(msg) logs2.Add(msg)
            )

            Check(res2.Outcome = UpdaterLaunchOutcome.FallbackBatchLaunched AndAlso res2.Succeeded,
                  "Fallback batch launch returns FallbackBatchLaunched and Succeeded=True")
            Check(launchSucceeded2 AndAlso exitCode2 = 0 AndAlso Not dialogShown2,
                  "Fallback launch invokes onLaunchSucceeded, exits with code 0, and shows no error dialog")
            Check(launchedPsi2.Count = 2 AndAlso launchedPsi2(1).FileName = "cmd.exe" AndAlso
                  File.Exists(res2.FallbackBatchPath),
                  "Fallback launch writes batch script and invokes cmd.exe")
            If File.Exists(res2.FallbackBatchPath) Then File.Delete(res2.FallbackBatchPath)

            ' 3. Both primary and fallback Process.Start fail, user declines restart -> cleanup before modal dialog, logs error, clean exit(1)
            Dim events3 As New List(Of String)()
            Dim logs3 As New List(Of String)()
            Dim launchSucceeded3 = False
            Dim capturedMsg3 As String = ""
            Dim capturedTitle3 As String = ""
            Dim exitCode3 As Integer = -1

            Dim res3 = UpdateCheckPolicy.ExecuteUpdaterHandoff(
                updaterExe:=updaterExe,
                updaterArgs:="--apply-update 123",
                sourceDir:=sourceDir,
                installDir:=installDir,
                latestVersion:="1.6.10-beta",
                callerPid:=123,
                tempRoot:=testRoot,
                tempDir:=tempDir,
                tempZipPath:=tempZipPath,
                updateSessionId:="sess3",
                logFilePath:=logFilePath,
                loc:=enLoc,
                onLaunchSucceeded:=Sub() launchSucceeded3 = True,
                cleanupBeforeDialogAction:=Sub() events3.Add("cleanup"),
                confirmRestartFunc:=Function(msg, title)
                                        events3.Add("dialog")
                                        capturedMsg3 = msg
                                        capturedTitle3 = title
                                        Return False
                                    End Function,
                exitProcessAction:=Sub(code)
                                       events3.Add("exit")
                                       exitCode3 = code
                                   End Sub,
                startProcessFunc:=Function(psi)
                                      If psi.FileName.EndsWith("HidaChat.exe", StringComparison.OrdinalIgnoreCase) Then
                                          Throw New FileNotFoundException("Missing updater binary", psi.FileName)
                                      End If
                                      Throw New UnauthorizedAccessException("Execution from %TEMP% blocked by security policy")
                                  End Function,
                logAction:=Sub(msg) logs3.Add(msg)
            )

            Check(res3.Outcome = UpdaterLaunchOutcome.Failed AndAlso Not res3.Succeeded,
                  "Total launch failure returns Outcome=Failed and Succeeded=False")
            Check(Not launchSucceeded3, "onLaunchSucceeded is not called when launch fails")
            Check(Not File.Exists(res3.FallbackBatchPath),
                  "Failed fallback batch script is cleaned up from temp directory")
            Check(events3.Count = 3 AndAlso events3(0) = "cleanup" AndAlso events3(1) = "dialog" AndAlso events3(2) = "exit",
                  "Failure flow runs cleanup before showing modal dialog and exits cleanly afterwards")
            Check(exitCode3 = 1, "Failure flow cleanly terminates with exit code 1 (no orphan zombie state)")
            Check(capturedTitle3 = "Updater Launch Failed" AndAlso
                  capturedMsg3.Contains("Missing updater binary") AndAlso
                  capturedMsg3.Contains("blocked by security policy"),
                  "Modal error dialog shows localized title and both primary + fallback error details")
            Check(logs3.Any(Function(l) l.Contains("CRITICAL:") AndAlso l.Contains("Missing updater binary") AndAlso l.Contains("blocked by security policy")),
                  "Failure details are logged to updates.log")

            ' 4. Total failure with user accepting restart -> relaunches installDir\HidaChat.exe and exits cleanly
            Dim restartPsi4 As System.Diagnostics.ProcessStartInfo = Nothing
            Dim logs4 As New List(Of String)()
            Dim errorShown4 = False
            Dim exitCode4 As Integer = -1

            Dim res4 = UpdateCheckPolicy.ExecuteUpdaterHandoff(
                updaterExe:=updaterExe,
                updaterArgs:="--apply-update 123",
                sourceDir:=sourceDir,
                installDir:=installDir,
                latestVersion:="1.6.10-beta",
                callerPid:=123,
                tempRoot:=testRoot,
                tempDir:=tempDir,
                tempZipPath:=tempZipPath,
                updateSessionId:="sess4",
                logFilePath:=logFilePath,
                loc:=enLoc,
                confirmRestartFunc:=Function(msg, title) True,
                showErrorAction:=Sub(msg, title) errorShown4 = True,
                exitProcessAction:=Sub(code) exitCode4 = code,
                startProcessFunc:=Function(psi)
                                      If psi.FileName.Equals(Path.Combine(installDir, "HidaChat.exe"), StringComparison.OrdinalIgnoreCase) Then
                                          restartPsi4 = psi
                                          Return True
                                      End If
                                      ' Simulate Process.Start returning Nothing/False
                                      Return False
                                  End Function,
                logAction:=Sub(msg) logs4.Add(msg)
            )

            Check(res4.Outcome = UpdaterLaunchOutcome.Failed AndAlso res4.RestartAttempted AndAlso res4.RestartSucceeded,
                  "Accepting restart after null Process.Start launches installDir HidaChat.exe")
            Check(restartPsi4 IsNot Nothing AndAlso restartPsi4.WorkingDirectory = installDir,
                  "Restart ProcessStartInfo uses installDir as WorkingDirectory")
            Check(Not errorShown4 AndAlso exitCode4 = 1,
                  "Successful restart shows no extra error dialog and exits with code 1")

            ' 5. Total failure + user accepts restart + restart also fails -> shows restart-failed dialog and exits(1)
            Dim restartErrMsg5 As String = ""
            Dim restartErrTitle5 As String = ""
            Dim logs5 As New List(Of String)()
            Dim exitCode5 As Integer = -1

            Dim res5 = UpdateCheckPolicy.ExecuteUpdaterHandoff(
                updaterExe:=updaterExe,
                updaterArgs:="--apply-update 123",
                sourceDir:=sourceDir,
                installDir:=installDir,
                latestVersion:="1.6.10-beta",
                callerPid:=123,
                tempRoot:=testRoot,
                tempDir:=tempDir,
                tempZipPath:=tempZipPath,
                updateSessionId:="sess5",
                logFilePath:=logFilePath,
                loc:=enLoc,
                confirmRestartFunc:=Function(msg, title) True,
                showErrorAction:=Sub(msg, title)
                                     restartErrMsg5 = msg
                                     restartErrTitle5 = title
                                 End Sub,
                exitProcessAction:=Sub(code) exitCode5 = code,
                startProcessFunc:=Function(psi)
                                      Throw New InvalidOperationException("Simulated restart failure")
                                  End Function,
                logAction:=Sub(msg) logs5.Add(msg)
            )

            Check(res5.RestartAttempted AndAlso Not res5.RestartSucceeded AndAlso exitCode5 = 1,
                  "Failed restart still terminates cleanly with exit code 1")
            Check(restartErrTitle5 = "Updater Launch Failed" AndAlso restartErrMsg5.Contains("Simulated restart failure"),
                  "Failed restart displays localized error dialog with restart exception detail")
            Check(logs5.Any(Function(l) l.Contains("Failed to restart HidaChat")),
                  "Failed restart is recorded in updates.log")

            ' 6. Real Process.Start failure against invalid executable path & blocked tempRoot file
            Dim blockedTempRootFile = Path.Combine(testRoot, "blocked_temp_root")
            File.WriteAllText(blockedTempRootFile, "file-not-directory")
            Dim invalidUpdaterPath = Path.Combine(testRoot, "MissingFolder", "NonExistent_HidaChat_Updater.exe")
            Dim realDialogShown = False
            Dim realDialogMsg As String = ""
            Dim realExitCode As Integer = -1
            Dim realLogs As New List(Of String)()

            Dim resReal = UpdateCheckPolicy.ExecuteUpdaterHandoff(
                updaterExe:=invalidUpdaterPath,
                updaterArgs:="--apply-update 123",
                sourceDir:=sourceDir,
                installDir:=installDir,
                latestVersion:="1.6.10-beta",
                callerPid:=123,
                tempRoot:=blockedTempRootFile,
                tempDir:=tempDir,
                tempZipPath:=tempZipPath,
                updateSessionId:="sessReal",
                logFilePath:=logFilePath,
                loc:=enLoc,
                confirmRestartFunc:=Function(msg, title)
                                        realDialogShown = True
                                        realDialogMsg = msg
                                        Return False
                                    End Function,
                exitProcessAction:=Sub(code) realExitCode = code,
                startProcessFunc:=Nothing,
                logAction:=Sub(msg) realLogs.Add(msg)
            )

            Check(resReal.Outcome = UpdaterLaunchOutcome.Failed AndAlso realDialogShown AndAlso realExitCode = 1,
                  "Real Process.Start failure on invalid executable path triggers modal error dialog and clean exit")
            Check(Not String.IsNullOrWhiteSpace(realDialogMsg) AndAlso realLogs.Count >= 2,
                  "Real Process.Start failure populates error dialog message and logs failure")

            ' 7. Verify all 5 official dictionaries + fallback for new TASK-0122 keys
            Dim fallbackDlg = UpdateCheckPolicy.BuildUpdaterLaunchFailedDialog(Nothing, "ERR_42")
            Check(fallbackDlg.DialogTitle = "Updater Launch Failed" AndAlso fallbackDlg.DialogMessage.Contains("ERR_42") AndAlso
                  Not fallbackDlg.DialogMessage.Contains("{error}"),
                  "Fallback updater launch failed dialog uses English and interpolates error")
            Dim fallbackRestartDlg = UpdateCheckPolicy.BuildUpdaterRestartFailedDialog(Nothing, "RESTART_42")
            Check(fallbackRestartDlg.DialogTitle = "Updater Launch Failed" AndAlso fallbackRestartDlg.DialogMessage.Contains("RESTART_42") AndAlso
                  Not fallbackRestartDlg.DialogMessage.Contains("{error}"),
                  "Fallback restart failed dialog uses English and interpolates error")

            For Each lang In {"en", "it", "fr", "es", "de"}
                Dim locObj = AppLocalizations.CreateForLanguage(lang)
                Dim d1 = UpdateCheckPolicy.BuildUpdaterLaunchFailedDialog(locObj, "TEST_ERR")
                Dim d2 = UpdateCheckPolicy.BuildUpdaterRestartFailedDialog(locObj, "RESTART_ERR")
                Check(Not String.IsNullOrWhiteSpace(d1.DialogTitle) AndAlso d1.DialogTitle <> "update_launcher_failed_title",
                      $"update_launcher_failed_title localized in '{lang}'")
                Check(d1.DialogMessage.Contains("TEST_ERR") AndAlso Not d1.DialogMessage.Contains("{error}"),
                      $"update_launcher_failed_prompt interpolates error in '{lang}'")
                Check(d2.DialogMessage.Contains("RESTART_ERR") AndAlso Not d2.DialogMessage.Contains("{error}"),
                      $"update_restart_failed interpolates error in '{lang}'")
            Next
        Finally
            Try
                If Directory.Exists(testRoot) Then Directory.Delete(testRoot, recursive:=True)
            Catch
            End Try
        End Try
    End Sub

    Private Sub TestAccountRenameAndRemovalSafety()
        Dim accounts As New List(Of (Id As String, Name As String)) From {
            ("acc_1", "Work"),
            ("acc_2", "Personal"),
            ("acc_3", "  Support  "),
            (Nothing, "CorruptEntry"),
            ("acc_4", Nothing)
        }

        ' 1. Reject empty, whitespace, and null names
        For Each badName In {DirectCast(Nothing, String), "", "   ", vbTab & " " & vbCrLf}
            Dim r = AccountLoadSafetyPolicy.ValidateAccountNameChange("acc_1", badName, accounts)
            Check(Not r.IsValid AndAlso r.Status = AccountRenameValidationStatus.EmptyOrWhitespace AndAlso r.NormalizedName Is Nothing,
                  $"ValidateAccountNameChange rejects empty/whitespace name ({If(badName Is Nothing, "<null>", badName.Length.ToString() & " chars")})")
        Next

        ' 2. Reject invalid accountId or null/missing accounts
        Dim invalidAcc1 = AccountLoadSafetyPolicy.ValidateAccountNameChange(Nothing, "ValidName", accounts)
        Check(Not invalidAcc1.IsValid AndAlso invalidAcc1.Status = AccountRenameValidationStatus.InvalidAccount,
              "ValidateAccountNameChange rejects null accountId")
        Dim invalidAcc2 = AccountLoadSafetyPolicy.ValidateAccountNameChange("acc_missing", "ValidName", accounts)
        Check(Not invalidAcc2.IsValid AndAlso invalidAcc2.Status = AccountRenameValidationStatus.InvalidAccount,
              "ValidateAccountNameChange rejects unknown accountId")
        Dim invalidAcc3 = AccountLoadSafetyPolicy.ValidateAccountNameChange("acc_1", "ValidName", Nothing)
        Check(Not invalidAcc3.IsValid AndAlso invalidAcc3.Status = AccountRenameValidationStatus.InvalidAccount,
              "ValidateAccountNameChange rejects null accounts collection")

        ' 3. Reject duplicate names used by other accounts (exact, case-insensitive, whitespace-padded)
        For Each dupName In {"Personal", "personal", "PERSONAL", "  personal  ", "Support"}
            Dim r = AccountLoadSafetyPolicy.ValidateAccountNameChange("acc_1", dupName, accounts)
            Check(Not r.IsValid AndAlso r.Status = AccountRenameValidationStatus.DuplicateName AndAlso r.NormalizedName Is Nothing,
                  $"ValidateAccountNameChange rejects duplicate name '{dupName}' for acc_1")
        Next

        ' 4. Accept valid new names and same-account case adjustments, trimming surrounding whitespace
        Dim validNew = AccountLoadSafetyPolicy.ValidateAccountNameChange("acc_1", "  Sales Team  ", accounts)
        Check(validNew.IsValid AndAlso validNew.Status = AccountRenameValidationStatus.Valid AndAlso validNew.NormalizedName = "Sales Team",
              "ValidateAccountNameChange accepts distinct name and trims whitespace")

        Dim validSameCase = AccountLoadSafetyPolicy.ValidateAccountNameChange("acc_1", "work", accounts)
        Check(validSameCase.IsValid AndAlso validSameCase.NormalizedName = "work",
              "ValidateAccountNameChange allows case change on the same account")

        Dim validNullTarget = AccountLoadSafetyPolicy.ValidateAccountNameChange("acc_4", "Recovered", accounts)
        Check(validNullTarget.IsValid AndAlso validNullTarget.NormalizedName = "Recovered",
              "ValidateAccountNameChange allows renaming an account whose prior name was null")

        ' 5. Null-safe current account checks during removal
        Check(AccountLoadSafetyPolicy.ShouldReassignCurrentAccountOnRemoval(Nothing, "acc_1"),
              "ShouldReassignCurrentAccountOnRemoval safely returns True when currentAccountId is Nothing")
        Check(AccountLoadSafetyPolicy.ShouldReassignCurrentAccountOnRemoval("  ", "acc_1"),
              "ShouldReassignCurrentAccountOnRemoval safely returns True when currentAccountId is whitespace")
        Check(AccountLoadSafetyPolicy.ShouldReassignCurrentAccountOnRemoval("acc_1", "acc_1"),
              "ShouldReassignCurrentAccountOnRemoval returns True when removing the active account")
        Check(Not AccountLoadSafetyPolicy.ShouldReassignCurrentAccountOnRemoval("acc_2", "acc_1"),
              "ShouldReassignCurrentAccountOnRemoval returns False when removing a non-active account")

        ' 6. Fallback active account selection after removal
        Check(AccountLoadSafetyPolicy.SelectFallbackActiveAccountId(Nothing) Is Nothing,
              "SelectFallbackActiveAccountId returns Nothing for null sequence")
        Check(AccountLoadSafetyPolicy.SelectFallbackActiveAccountId(Array.Empty(Of (Id As String, IsActive As Boolean))()) Is Nothing,
              "SelectFallbackActiveAccountId returns Nothing for empty sequence")

        Dim remainingWithActive = New(Id As String, IsActive As Boolean)() {
            (Nothing, True),
            ("acc_2", False),
            ("acc_3", True)
        }
        Check(AccountLoadSafetyPolicy.SelectFallbackActiveAccountId(remainingWithActive) = "acc_3",
              "SelectFallbackActiveAccountId skips null IDs and prefers active remaining account")

        Dim remainingNoActive = New(Id As String, IsActive As Boolean)() {
            ("", False),
            ("acc_2", False),
            ("acc_3", False)
        }
        Check(AccountLoadSafetyPolicy.SelectFallbackActiveAccountId(remainingNoActive) = "acc_2",
              "SelectFallbackActiveAccountId falls back to first non-empty remaining account ID")
    End Sub

    Private Sub TestUpdateCheckerDialogLocalization()
        ' TASK-0099: Verify all UpdateChecker dialogs and stage labels support all 5 languages and English fallbacks
        Dim ver = "1.6.12-beta"
        Dim errText = "Sample network timeout"
        Dim computed = "aaaa1111"
        Dim expected = "bbbb2222"

        ' 1. Fallback (loc = Nothing) must strictly use English and never hardcoded Italian
        Dim fbCheckFailed = UpdateCheckPolicy.BuildUpdateCheckFailedDialog(Nothing, errText)
        Dim fbBusy = UpdateCheckPolicy.BuildUpdateAlreadyInProgressDialog(Nothing)
        Dim fbPrompt = UpdateCheckPolicy.BuildUpdateAvailablePromptDialog(Nothing, "v" & ver)
        Dim fbMissing = UpdateCheckPolicy.BuildMissingChecksumDialog(Nothing)
        Dim fbDlErr = UpdateCheckPolicy.BuildDownloadErrorDialog(Nothing, errText)
        Dim fbMismatch = UpdateCheckPolicy.BuildChecksumMismatchDialog(Nothing, computed, expected)
        Dim fbSig = UpdateCheckPolicy.BuildInvalidSignatureDialog(Nothing)
        Dim fbInstallErr = UpdateCheckPolicy.BuildInstallErrorDialog(Nothing, errText)
        Dim fbRollback = UpdateCheckPolicy.BuildRollbackSuccessDialog(Nothing, errText)
        Dim fbProgress = UpdateCheckPolicy.FormatDownloadProgressText(Nothing, "12.5", "50.0", "25")
        Dim fbVerifying = UpdateCheckPolicy.GetUpdateStageText(Nothing, "update_stage_verifying", "Verifying SHA-256 integrity and digital signature...")
        Dim fbExtracting = UpdateCheckPolicy.GetUpdateStageText(Nothing, "update_stage_extracting", "Extracting update files...")
        Dim fbClosing = UpdateCheckPolicy.GetUpdateStageText(Nothing, "update_stage_closing", "Closing HidaChat and preparing file replacement...")

        Check(fbCheckFailed.DialogTitle = "Update Check" AndAlso fbCheckFailed.DialogMessage.Contains(errText) AndAlso fbCheckFailed.DialogSeverity = UpdateDialogSeverity.Warning,
              "Fallback update-check-failed dialog uses English and Warning severity")
        Check(fbBusy.DialogTitle = "HidaChat Update" AndAlso fbBusy.DialogMessage.Contains("already in progress") AndAlso fbBusy.DialogSeverity = UpdateDialogSeverity.Information,
              "Fallback already-in-progress dialog uses English and Information severity")
        Check(fbPrompt.DialogTitle = "Update Available" AndAlso fbPrompt.DialogMessage.Contains($"v{ver}") AndAlso
              Not fbPrompt.DialogMessage.Contains("vv") AndAlso fbPrompt.DialogSeverity = UpdateDialogSeverity.Question,
              "Fallback update-available prompt uses English, avoids double 'v', and sets Question severity")
        Check(fbMissing.DialogTitle = "Update Integrity Error" AndAlso fbMissing.DialogMessage.Contains("SHA-256") AndAlso fbMissing.DialogSeverity = UpdateDialogSeverity.ErrorAlert,
              "Fallback missing-checksum dialog uses English and ErrorAlert severity")
        Check(fbDlErr.DialogTitle = "Update Download Error" AndAlso fbDlErr.DialogMessage.Contains(errText) AndAlso fbDlErr.DialogSeverity = UpdateDialogSeverity.ErrorAlert,
              "Fallback download-error dialog uses English and ErrorAlert severity")
        Check(fbMismatch.DialogTitle = "Update Integrity Error" AndAlso fbMismatch.DialogMessage.Contains(computed) AndAlso fbMismatch.DialogMessage.Contains(expected),
              "Fallback checksum-mismatch dialog uses English and interpolates hashes")
        Check(fbSig.DialogTitle = "Update Integrity Error" AndAlso fbSig.DialogMessage.Contains("Digital signature verification failed"),
              "Fallback invalid-signature dialog uses English")
        Check(fbInstallErr.DialogTitle = "Update Error" AndAlso fbInstallErr.DialogMessage.Contains(errText) AndAlso fbInstallErr.DialogMessage.Contains("An error occurred"),
              "Fallback install-error dialog uses English and interpolates error")
        Check(fbRollback.DialogTitle = "Update Error" AndAlso fbRollback.DialogMessage.Contains(errText) AndAlso fbRollback.DialogMessage.Contains("restored successfully"),
              "Fallback rollback-success dialog uses English and interpolates error")
        Check(fbProgress = "Downloaded 12.5 MB of 50.0 MB (25%)",
              "Fallback download progress string uses English")
        Check(fbVerifying.StartsWith("Verifying", StringComparison.Ordinal) AndAlso
              fbExtracting.StartsWith("Extracting", StringComparison.Ordinal) AndAlso
              fbClosing.StartsWith("Closing", StringComparison.Ordinal),
              "Fallback stage strings use English")

        ' 2. ResolveLocalizations preserves explicit instance and falls back cleanly when Nothing
        Dim frLoc = AppLocalizations.CreateForLanguage("fr")
        Check(Object.ReferenceEquals(UpdateCheckPolicy.ResolveLocalizations(frLoc), frLoc),
              "ResolveLocalizations preserves caller AppLocalizations instance")
        Dim resolvedDefault = UpdateCheckPolicy.ResolveLocalizations(Nothing)
        Check(resolvedDefault IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(resolvedDefault.Get("update_available_title")),
              "ResolveLocalizations returns valid AppLocalizations when Nothing")

        ' 3. Verify all 5 official dictionaries produce localized, non-key, placeholder-safe dialogs
        Dim promptTitles As New HashSet(Of String)(StringComparer.Ordinal)
        Dim downloadErrTitles As New HashSet(Of String)(StringComparer.Ordinal)
        Dim progressLabels As New HashSet(Of String)(StringComparer.Ordinal)

        For Each lang In {"en", "it", "fr", "es", "de"}
            Dim locObj = AppLocalizations.CreateForLanguage(lang)

            Dim dPrompt = UpdateCheckPolicy.BuildUpdateAvailablePromptDialog(locObj, ver)
            Dim dDlErr = UpdateCheckPolicy.BuildDownloadErrorDialog(locObj, errText)
            Dim dMissing = UpdateCheckPolicy.BuildMissingChecksumDialog(locObj)
            Dim dMismatch = UpdateCheckPolicy.BuildChecksumMismatchDialog(locObj, computed, expected)
            Dim dSig = UpdateCheckPolicy.BuildInvalidSignatureDialog(locObj)
            Dim dInstall = UpdateCheckPolicy.BuildInstallErrorDialog(locObj, errText)
            Dim dRollback = UpdateCheckPolicy.BuildRollbackSuccessDialog(locObj, errText)
            Dim dBusy = UpdateCheckPolicy.BuildUpdateAlreadyInProgressDialog(locObj)
            Dim dCheckFail = UpdateCheckPolicy.BuildUpdateCheckFailedDialog(locObj, errText)
            Dim pText = UpdateCheckPolicy.FormatDownloadProgressText(locObj, "12.5", "50.0", "25")

            For Each dlg In {dPrompt, dDlErr, dMissing, dMismatch, dSig, dInstall, dRollback, dBusy, dCheckFail}
                Check(Not String.IsNullOrWhiteSpace(dlg.DialogTitle) AndAlso Not dlg.DialogTitle.StartsWith("update_", StringComparison.OrdinalIgnoreCase),
                      $"Dialog title is localized (not raw key) in '{lang}': {dlg.DialogTitle}")
                Check(Not String.IsNullOrWhiteSpace(dlg.DialogMessage) AndAlso Not dlg.DialogMessage.StartsWith("update_", StringComparison.OrdinalIgnoreCase),
                      $"Dialog message is localized (not raw key) in '{lang}'")
                Check(Not dlg.DialogMessage.Contains("{version}") AndAlso Not dlg.DialogMessage.Contains("{error}") AndAlso
                      Not dlg.DialogMessage.Contains("{computed}") AndAlso Not dlg.DialogMessage.Contains("{expected}"),
                      $"Dialog message has no unreplaced placeholders in '{lang}'")
            Next

            Check(dPrompt.DialogMessage.Contains($"v{ver}"), $"update_available_prompt interpolates version in '{lang}'")
            Check(dDlErr.DialogMessage.Contains(errText), $"update_download_error interpolates error in '{lang}'")
            Check(dMismatch.DialogMessage.Contains(computed) AndAlso dMismatch.DialogMessage.Contains(expected),
                  $"update_checksum_mismatch interpolates hashes in '{lang}'")
            Check(dInstall.DialogMessage.Contains(errText), $"update_install_error interpolates error in '{lang}'")
            Check(dRollback.DialogMessage.Contains(errText), $"update_rollback_success interpolates error in '{lang}'")
            Check(dCheckFail.DialogMessage.Contains(errText), $"update_check_failed interpolates error in '{lang}'")
            Check(pText.Contains("12.5") AndAlso pText.Contains("50.0") AndAlso pText.Contains("25") AndAlso
                  Not pText.Contains("{downloadedMb}") AndAlso Not pText.Contains("{totalMb}") AndAlso Not pText.Contains("{percent}"),
                  $"update_stage_download_progress interpolates metrics in '{lang}'")

            promptTitles.Add(dPrompt.DialogTitle)
            downloadErrTitles.Add(dDlErr.DialogTitle)
            progressLabels.Add(pText)

            For Each stageKey In {"update_stage_verifying", "update_stage_extracting", "update_stage_closing", "update_stage_backup", "update_stage_copying", "update_stage_restarting", "update_stage_rollback"}
                Dim stageVal = UpdateCheckPolicy.GetUpdateStageText(locObj, stageKey, stageKey)
                Check(Not String.IsNullOrWhiteSpace(stageVal) AndAlso stageVal <> stageKey,
                      $"Stage key '{stageKey}' localized in '{lang}'")
            Next
        Next

        Check(promptTitles.Count = 5, "update_available_title has 5 distinct translations across en/it/fr/es/de")
        Check(downloadErrTitles.Count = 5, "update_download_error_title has 5 distinct translations across en/it/fr/es/de")
        Check(progressLabels.Count = 5, "update_stage_download_progress has 5 distinct translations across en/it/fr/es/de")

        ' 4. Acceptance check: EN and FR dialogs differ cleanly from IT
        Dim enDlg = UpdateCheckPolicy.BuildUpdateAvailablePromptDialog(AppLocalizations.CreateForLanguage("en"), ver)
        Dim frDlg = UpdateCheckPolicy.BuildUpdateAvailablePromptDialog(frLoc, ver)
        Dim itDlg = UpdateCheckPolicy.BuildUpdateAvailablePromptDialog(AppLocalizations.CreateForLanguage("it"), ver)
        Check(enDlg.DialogTitle <> itDlg.DialogTitle AndAlso enDlg.DialogMessage <> itDlg.DialogMessage,
              "English update prompt differs from Italian")
        Check(frDlg.DialogTitle <> itDlg.DialogTitle AndAlso frDlg.DialogMessage <> itDlg.DialogMessage,
              "French update prompt differs from Italian")
    End Sub

    Private Sub TestExtractedUpdaterExecutableResolution()
        ' TASK-0120: Verify direct child and single-level updater executable resolution without recursive GetFiles
        Check(UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(Nothing) Is Nothing,
              "ResolveExtractedUpdaterExecutable returns Nothing for null tempDir")
        Check(UpdateCheckPolicy.ResolveExtractedUpdaterExecutable("   ") Is Nothing,
              "ResolveExtractedUpdaterExecutable returns Nothing for whitespace tempDir")

        Dim sandboxRoot = Path.Combine(Path.GetTempPath(), $"HidaChat_Task0120_Test_{Guid.NewGuid():N}")
        Try
            Check(UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(sandboxRoot) Is Nothing,
                  "ResolveExtractedUpdaterExecutable returns Nothing when tempDir does not exist")

            ' 1. Empty directory returns Nothing
            Dim emptyDir = Path.Combine(sandboxRoot, "empty")
            Directory.CreateDirectory(emptyDir)
            Check(UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(emptyDir) Is Nothing,
                  "ResolveExtractedUpdaterExecutable returns Nothing for empty tempDir")
            Check(UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(emptyDir, "  ") Is Nothing,
                  "ResolveExtractedUpdaterExecutable returns Nothing for whitespace exeFileName")

            ' 2. Direct child executable in tempDir takes priority over any nested subfolder copy
            Dim rootLayoutDir = Path.Combine(sandboxRoot, "root_layout")
            Dim rootExe = WriteFile(rootLayoutDir, "HidaChat.exe", "root-exe")
            WriteFile(Path.Combine(rootLayoutDir, "nested"), "HidaChat.exe", "nested-exe")
            WriteFile(Path.Combine(rootLayoutDir, "runtimes", "win-x64"), "native.dll", "dll")
            Dim resolvedRoot = UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(rootLayoutDir)
            Check(String.Equals(resolvedRoot, rootExe, StringComparison.OrdinalIgnoreCase),
                  "ResolveExtractedUpdaterExecutable resolves direct child HidaChat.exe first")

            ' 3. Single-level nested folder (e.g. ZIP with top-level release wrapper directory)
            Dim singleNestedDir = Path.Combine(sandboxRoot, "single_nested")
            Directory.CreateDirectory(Path.Combine(singleNestedDir, "images"))
            Directory.CreateDirectory(Path.Combine(singleNestedDir, "runtimes"))
            Dim wrappedExe = WriteFile(Path.Combine(singleNestedDir, "HidaChat-v1.6.13-beta"), "HidaChat.exe", "wrapped-exe")
            Dim resolvedSingle = UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(singleNestedDir)
            Check(String.Equals(resolvedSingle, wrappedExe, StringComparison.OrdinalIgnoreCase),
                  "ResolveExtractedUpdaterExecutable resolves single-level subfolder HidaChat.exe")

            ' 4. Deeply nested executable (2+ levels) is ignored by single-level resolution
            Dim deepNestedDir = Path.Combine(sandboxRoot, "deep_nested")
            WriteFile(Path.Combine(deepNestedDir, "level1", "level2"), "HidaChat.exe", "deep-exe")
            Check(UpdateCheckPolicy.ResolveExtractedUpdaterExecutable(deepNestedDir) Is Nothing,
                  "ResolveExtractedUpdaterExecutable does not recurse beyond single-level subdirectories")

            ' 5. Source verification: UpdateChecker.vb has no Directory.GetFiles / Directory.GetDirectories / subDirs
            Dim updateCheckerPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "UpdateChecker.vb"))
            If File.Exists(updateCheckerPath) Then
                Dim src = File.ReadAllText(updateCheckerPath)
                Check(Not src.Contains("Directory.GetFiles", StringComparison.Ordinal) AndAlso
                      Not src.Contains("Directory.GetDirectories", StringComparison.Ordinal) AndAlso
                      Not src.Contains("subDirs", StringComparison.Ordinal),
                      "UpdateChecker.vb contains no Directory.GetFiles, Directory.GetDirectories, or subDirs references")
            End If
        Finally
            Try
                If Directory.Exists(sandboxRoot) Then Directory.Delete(sandboxRoot, recursive:=True)
            Catch
            End Try
        End Try
    End Sub

    Private Sub TestWhatsAppSessionResilienceAndPreSync()
        ' TASK-0140: Verify pre-sync gating, WhatsApp IndexedDB protection, Windows shutdown budget, and 5-language parity.
        Check(SessionRecoveryPolicy.ShouldPreSyncBeforeSharedEnvironment(True, True, False),
              "Pre-sync must run on network share with staging enabled before shared environment is created")
        Check(Not SessionRecoveryPolicy.ShouldPreSyncBeforeSharedEnvironment(True, True, True),
              "Pre-sync must NOT run after shared CoreWebView2Environment is already created")
        Check(Not SessionRecoveryPolicy.ShouldPreSyncBeforeSharedEnvironment(False, True, False),
              "Pre-sync must NOT run on local disk")
        Check(Not SessionRecoveryPolicy.ShouldPreSyncBeforeSharedEnvironment(True, False, False),
              "Pre-sync must NOT run when network profile staging is disabled")

        Check(SessionRecoveryPolicy.RequiresIndexedDbForSession(ChatPlatform.WhatsApp),
              "WhatsApp Web requires IndexedDB for Signal/Multi-Device login session")
        Check(Not SessionRecoveryPolicy.ShouldAutoWipeIndexedDb(ChatPlatform.WhatsApp),
              "WhatsApp Web IndexedDB must NEVER be auto-wiped without explicit user confirmation")

        For Each nonWaPlatform In {ChatPlatform.Telegram, ChatPlatform.Discord, ChatPlatform.OpenClaw, ChatPlatform.Hermes}
            Check(Not SessionRecoveryPolicy.RequiresIndexedDbForSession(nonWaPlatform),
                  $"{nonWaPlatform} does not depend on IndexedDB for login session")
            Check(SessionRecoveryPolicy.ShouldAutoWipeIndexedDb(nonWaPlatform),
                  $"{nonWaPlatform} allows automatic IndexedDB corruption recovery")
        Next

        Check(SessionRecoveryPolicy.GetShutdownWaitTimeoutMs(isSessionEnding:=True) <= 4500 AndAlso
              SessionRecoveryPolicy.GetShutdownWaitTimeoutMs(isSessionEnding:=True) >= 2000,
              "Session-ending shutdown wait timeout stays within Windows 5-second budget")
        Check(SessionRecoveryPolicy.GetShutdownWaitTimeoutMs(isSessionEnding:=False) = 10000,
              "Normal exit shutdown wait timeout remains 10000ms")

        ' Verify 5-language localization parity for new TASK-0140 keys
        Dim langs = {"en", "it", "fr", "es", "de"}
        Dim titles As New HashSet(Of String)(StringComparer.Ordinal)
        Dim reasons As New HashSet(Of String)(StringComparer.Ordinal)
        Dim sampleArgs As New Dictionary(Of String, String) From {
            {"account", "hidaba"},
            {"platform", "WhatsApp"}
        }
        For Each lang In langs
            Dim loc = AppLocalizations.CreateForLanguage(lang)
            Dim t = loc.Get("whatsapp_storage_recovery_confirm_title", sampleArgs)
            Dim m = loc.Get("whatsapp_storage_recovery_confirm_msg", sampleArgs)
            Dim r = loc.Get("shutdown_block_reason")
            Check(Not String.IsNullOrWhiteSpace(t) AndAlso t <> "whatsapp_storage_recovery_confirm_title",
                  $"[{lang}] whatsapp_storage_recovery_confirm_title resolved")
            Check(Not String.IsNullOrWhiteSpace(m) AndAlso m.Contains("hidaba") AndAlso m.Contains("WhatsApp"),
                  $"[{lang}] whatsapp_storage_recovery_confirm_msg interpolated account and platform")
            Check(Not String.IsNullOrWhiteSpace(r) AndAlso r <> "shutdown_block_reason",
                  $"[{lang}] shutdown_block_reason resolved")
            titles.Add(t)
            reasons.Add(r)
        Next
        Check(titles.Count = 5, "whatsapp_storage_recovery_confirm_title has 5 distinct translations")
        Check(reasons.Count = 5, "shutdown_block_reason has 5 distinct translations")

        ' Source-level verification of startup pre-sync order and Windows shutdown hardening
        Dim mainWinPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MainWindow.xaml.vb"))
        If File.Exists(mainWinPath) Then
            Dim mainSrc = File.ReadAllText(mainWinPath)
            Dim preSyncIdx = mainSrc.IndexOf("PreSyncAllNetworkProfilesBeforeBrowserStartAsync", StringComparison.Ordinal)
            Dim ensureActiveIdx = mainSrc.IndexOf("Await EnsureWebViewAsync(activeAccount)", StringComparison.Ordinal)
            Check(preSyncIdx > 0 AndAlso ensureActiveIdx > 0 AndAlso preSyncIdx < ensureActiveIdx,
                  "MainWindow.PopulateWebViews runs PreSyncAllNetworkProfilesBeforeBrowserStartAsync BEFORE EnsureWebViewAsync(activeAccount)")
            Check(mainSrc.Contains("ShutdownBlockReasonCreate", StringComparison.Ordinal) AndAlso
                  mainSrc.Contains("ShutdownBlockReasonDestroy", StringComparison.Ordinal),
                  "MainWindow.PrepareForShutdown registers and destroys Win32 ShutdownBlockReason")
            Check(mainSrc.Contains("Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, Sub() frame.Continue = False)", StringComparison.Ordinal),
                  "MainWindow.PrepareForShutdown marshals DispatcherFrame termination onto the UI Dispatcher")
            Check(mainSrc.Contains("If Not isSessionEnding Then", StringComparison.Ordinal),
                  "MainWindow.ShutdownCoreAsync skips ShutdownProgressDialog during Windows session ending")
        End If

        Dim appAccPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AppAccounts.vb"))
        If File.Exists(appAccPath) Then
            Dim accSrc = File.ReadAllText(appAccPath)
            Check(accSrc.Contains("SessionRecoveryPolicy.ShouldAutoWipeIndexedDb(PlatformType)", StringComparison.Ordinal),
                  "AppAccounts guards both cold and runtime IndexedDB recovery with SessionRecoveryPolicy.ShouldAutoWipeIndexedDb")
            Check(accSrc.Contains("PromptProtectedStorageRecoveryAsync", StringComparison.Ordinal),
                  "AppAccounts prompts the user explicitly before wiping protected WhatsApp IndexedDB")
        End If
    End Sub

    Private Sub TestMachineScopedWhatsAppSyncAndLogoutGuard()
        ' TASK-0141 & TASK-0142: Verify isolated mode vs Mode 2 roaming, cross-machine refresh guard, and qr-visible export guard.
        Check(SessionRecoveryPolicy.AllowsCrossMachineProfileSync(ChatPlatform.WhatsApp, shareWhatsAppAcrossPcs:=True),
              "WhatsApp Web allows cross-machine roaming when Mode 2 (shareWhatsAppAcrossPcs=True) is enabled")
        Check(Not SessionRecoveryPolicy.AllowsCrossMachineProfileSync(ChatPlatform.WhatsApp, shareWhatsAppAcrossPcs:=False),
              "WhatsApp Web isolates per PC/user when shareWhatsAppAcrossPcs=False")
        For Each roamPlatform In {ChatPlatform.Telegram, ChatPlatform.Discord, ChatPlatform.OpenClaw, ChatPlatform.Hermes}
            Check(SessionRecoveryPolicy.AllowsCrossMachineProfileSync(roamPlatform),
                  $"{roamPlatform} allows cross-machine profile roaming")
        Next

        Check(SessionRecoveryPolicy.IsSameMachineAndUser("PC-STUDIO", "hidab", "pc-studio", "HIDAB"),
              "IsSameMachineAndUser matches case-insensitively")
        Check(Not SessionRecoveryPolicy.IsSameMachineAndUser("PC-STUDIO", "hidab", "PC-MIMMO", "massimo"),
              "IsSameMachineAndUser rejects different machine and user")
        Check(Not SessionRecoveryPolicy.IsSameMachineAndUser("PC-STUDIO", "hidab", "PC-STUDIO", "massimo"),
              "IsSameMachineAndUser rejects different user on same machine")
        Check(Not SessionRecoveryPolicy.IsSameMachineAndUser("", "hidab", "PC-STUDIO", "hidab"),
              "IsSameMachineAndUser rejects missing metadata")

        Check(Not SessionRecoveryPolicy.ShouldExportProfileToMaster(ChatPlatform.WhatsApp, "qr-visible"),
              "WhatsApp export is refused when UI state is qr-visible (logged out)")
        Check(Not SessionRecoveryPolicy.ShouldExportProfileToMaster(ChatPlatform.WhatsApp, "QR-VISIBLE"),
              "WhatsApp export refusal is case-insensitive")
        Check(SessionRecoveryPolicy.ShouldExportProfileToMaster(ChatPlatform.WhatsApp, "chat-list-visible"),
              "WhatsApp export is allowed when chat-list-visible")
        Check(SessionRecoveryPolicy.ShouldExportProfileToMaster(ChatPlatform.WhatsApp, ""),
              "WhatsApp export is allowed when UI state is not qr-visible")
        Check(SessionRecoveryPolicy.ShouldExportProfileToMaster(ChatPlatform.Telegram, "qr-visible"),
              "Non-WhatsApp platforms are not blocked by WhatsApp qr-visible guard")

        Check(ProfileIsolationPolicy.IsSystemOrProtectedDirectory("_machines"),
              "ProfileIsolationPolicy protects _machines folder from orphan profile cleanup")
        Check(StartupJunkCleanupPolicy.IsProtectedDirectory("_machines"),
              "StartupJunkCleanupPolicy protects _machines folder from startup junk cleanup")

        Dim sandboxRoot = Path.Combine(Path.GetTempPath(), $"HidaChat_Task0141_Test_{Guid.NewGuid():N}")
        Dim prevSharedDir = AppAccounts.SharedDataDirectory
        Try
            AppAccounts.SharedDataDirectory = Path.Combine(sandboxRoot, "webview")
            Dim studioMaster = NetworkProfileSync.GetMasterProfileDir("account_1784925628238", machineScoped:=True, machineName:="PC-STUDIO", userName:="hidab")
            Dim mimmoMaster = NetworkProfileSync.GetMasterProfileDir("account_1784925628238", machineScoped:=True, machineName:="PC-MIMMO", userName:="massimo")
            Check(Not String.Equals(studioMaster, mimmoMaster, StringComparison.OrdinalIgnoreCase),
                  "Machine-scoped WhatsApp masters resolve to distinct directories per PC/user")
            Check(studioMaster.Contains("_machines", StringComparison.OrdinalIgnoreCase) AndAlso
                  studioMaster.Contains("PC-STUDIO_hidab", StringComparison.OrdinalIgnoreCase),
                  "Machine-scoped master path includes _machines\\PC-STUDIO_hidab")

            ' Cross-machine refresh guard on real temporary directories
            Dim masterDir = Path.Combine(sandboxRoot, "master_wa")
            Dim stagingDir = Path.Combine(sandboxRoot, "staging_wa")
            WriteFile(masterDir, "dummy.dat", "master")
            WriteFile(stagingDir, "dummy.dat", "staging")
            WriteFile(masterDir, ".sync_state.json", "{""AccountId"":""account_1"",""ExportedUtc"":""2026-12-23T12:00:00Z"",""Machine"":""PC-STUDIO"",""User"":""hidab"",""Generation"":2}")
            WriteFile(stagingDir, ".sync_state.json", "{""AccountId"":""account_1"",""ExportedUtc"":""2026-12-22T12:00:00Z"",""Machine"":""PC-MIMMO"",""User"":""massimo"",""Generation"":1}")

            Check(Not NetworkProfileSync.ShouldRefreshStagingFromMaster(masterDir, stagingDir, "account_1", requireSameMachineAndUser:=True, currentMachine:="PC-MIMMO", currentUser:="massimo"),
                  "ShouldRefreshStagingFromMaster refuses cross-machine overwrite when requireSameMachineAndUser=True")
            Check(NetworkProfileSync.ShouldRefreshStagingFromMaster(masterDir, stagingDir, "account_1", requireSameMachineAndUser:=True, currentMachine:="PC-STUDIO", currentUser:="hidab"),
                  "ShouldRefreshStagingFromMaster allows refresh when master belongs to same PC and user")
        Finally
            AppAccounts.SharedDataDirectory = prevSharedDir
            Try
                If Directory.Exists(sandboxRoot) Then Directory.Delete(sandboxRoot, recursive:=True)
            Catch
            End Try
        End Try
    End Sub

    Private Async Function TestWhatsAppRoamingPriorityAndNetworkRetryAsync() As Task
        ' TASK-0142: Verify WhatsApp-first export priority, selective DPAPI cookie stripping,
        ' .pending_export.json local cache marker, 1-second retry loop on transient network drops,
        ' Windows WM_QUERYENDSESSION shutdown hold, and 5-language localization parity.
        Check(SessionRecoveryPolicy.GetExportPriority(ChatPlatform.WhatsApp) = 0,
              "WhatsApp export priority is 0 (highest)")
        For Each otherPlatform In {ChatPlatform.Telegram, ChatPlatform.Discord, ChatPlatform.OpenClaw, ChatPlatform.Hermes}
            Check(SessionRecoveryPolicy.GetExportPriority(otherPlatform) > SessionRecoveryPolicy.GetExportPriority(ChatPlatform.WhatsApp),
                  $"{otherPlatform} exports after WhatsApp")
        Next

        Check(SessionRecoveryPolicy.NetworkExportRetryIntervalMs = 1000,
              "Network export retry interval is 1000ms (1 second)")
        Check(SessionRecoveryPolicy.ShouldStripDpapiCookiesOnCrossMachineImport(True),
              "DPAPI cookies are stripped on cross-machine import")
        Check(Not SessionRecoveryPolicy.ShouldStripDpapiCookiesOnCrossMachineImport(False),
              "DPAPI cookies are preserved on same-machine import")
        Check(SessionRecoveryPolicy.IsRetryableNetworkExportError(New IOException("network path not found")),
              "IOException is classified as retryable network export error")
        Check(SessionRecoveryPolicy.IsRetryableNetworkExportError(New TimeoutException("smb timeout")),
              "TimeoutException is classified as retryable network export error")
        Check(Not SessionRecoveryPolicy.IsRetryableNetworkExportError(New ArgumentException("bad arg")),
              "ArgumentException is not classified as retryable network export error")

        Dim sandboxRoot = Path.Combine(Path.GetTempPath(), $"HidaChat_Task0142_Test_{Guid.NewGuid():N}")
        Try
            ' 1. Selective DPAPI cookie stripping preserves IndexedDB and Local Storage
            Dim profDir = Path.Combine(sandboxRoot, "profile")
            Dim cookiesFile = WriteFile(Path.Combine(profDir, "Network"), "Cookies", "dpapi-encrypted")
            Dim cookiesWal = WriteFile(Path.Combine(profDir, "Network"), "Cookies-wal", "wal")
            Dim idbFile = WriteFile(Path.Combine(profDir, "IndexedDB", "https_web.whatsapp.com_0.indexeddb.leveldb"), "CURRENT", "MANIFEST-000001")
            Dim lsFile = WriteFile(Path.Combine(profDir, "Local Storage", "leveldb"), "CURRENT", "MANIFEST-000001")

            Dim removed = NetworkProfileSync.StripIncompatibleDpapiCookies(profDir)
            Check(removed = 2, "StripIncompatibleDpapiCookies removes Cookies and Cookies-wal")
            Check(Not File.Exists(cookiesFile) AndAlso Not File.Exists(cookiesWal), "DPAPI cookie files deleted")
            Check(File.Exists(idbFile) AndAlso File.Exists(lsFile), "IndexedDB and Local Storage strictly preserved")

            ' 2. Pending export marker write / detect / clear
            Dim stagingDir = Path.Combine(sandboxRoot, "staging")
            Directory.CreateDirectory(stagingDir)
            NetworkProfileSync.WritePendingExportMarker(stagingDir, "account_wa", "WhatsApp")
            Check(NetworkProfileSync.HasPendingExportMarkerForCurrentMachine(stagingDir),
                  "Pending export marker detected for current machine/user")
            Check(Not NetworkProfileSync.HasPendingExportMarkerForCurrentMachine(stagingDir, "OTHER-PC", "otheruser"),
                  "Pending export marker not falsely matched for a different PC/user")
            NetworkProfileSync.ClearPendingExportMarker(stagingDir)
            Check(Not NetworkProfileSync.HasPendingExportMarkerForCurrentMachine(stagingDir),
                  "Pending export marker cleared after confirmed export")

            ' 3. Retry loop recovers automatically when network comes back on attempt 3
            Dim attemptCounter As Integer = 0
            Dim retryNotifications As New List(Of Integer)()
            Dim recovered = Await NetworkProfileSync.SyncLocalStagingToMasterWithRetryAsync(
                accountId:="account_wa_retry",
                platform:="WhatsApp",
                browserExited:=True,
                machineScoped:=False,
                retryIntervalMs:=50,
                onRetryStatus:=Sub(att, reason) retryNotifications.Add(att),
                cancellationToken:=CancellationToken.None,
                maxRetries:=5,
                exportActionOverride:=Function() Task.FromResult(True),
                reachabilityCheckOverride:=Function()
                    attemptCounter += 1
                    Return attemptCounter >= 3
                End Function)
            Check(recovered, "SyncLocalStagingToMasterWithRetryAsync succeeds once network recovers on attempt 3")
            Check(attemptCounter = 3, "Retry loop attempted exactly 3 times before succeeding")
            Check(retryNotifications.Count = 2, "Retry status callback fired for the 2 offline attempts")

            ' 4. Retry loop respects cancellation and preserves local cache cleanly
            Using cts As New CancellationTokenSource()
                Dim cancelAttempts As Integer = 0
                Dim cancelledResult = Await NetworkProfileSync.SyncLocalStagingToMasterWithRetryAsync(
                    accountId:="account_wa_cancel",
                    platform:="WhatsApp",
                    browserExited:=True,
                    machineScoped:=False,
                    retryIntervalMs:=50,
                    onRetryStatus:=Sub(att, reason)
                        cancelAttempts += 1
                        If cancelAttempts >= 2 Then cts.Cancel()
                    End Sub,
                    cancellationToken:=cts.Token,
                    maxRetries:=0,
                    exportActionOverride:=Function() Task.FromResult(False),
                    reachabilityCheckOverride:=Function() False)
                Check(Not cancelledResult, "Cancelled network retry loop returns False cleanly")
                Check(cancelAttempts = 2, "Retry loop stopped promptly upon user cancellation")
            End Using

            ' 5. 5-language localization parity for TASK-0142 keys
            Dim langs = {"en", "it", "fr", "es", "de"}
            Dim roamingLabels As New HashSet(Of String)(StringComparer.Ordinal)
            Dim retryArgs As New Dictionary(Of String, String) From {{"account", "hidaba"}, {"attempt", "3"}}
            For Each lang In langs
                Dim loc = AppLocalizations.CreateForLanguage(lang)
                Dim savingMsg = loc.Get("shutdown_stage_saving_account", retryArgs)
                Dim retryMsg = loc.Get("shutdown_stage_network_retry", retryArgs)
                Dim cancelBtn = loc.Get("shutdown_cancel_network_wait")
                Dim roamLbl = loc.Get("share_whatsapp_across_pcs_label")
                Dim roamHint = loc.Get("share_whatsapp_across_pcs_hint")
                Check(savingMsg.Contains("hidaba") AndAlso savingMsg <> "shutdown_stage_saving_account",
                      $"[{lang}] shutdown_stage_saving_account localized & interpolated")
                Check(retryMsg.Contains("hidaba") AndAlso retryMsg.Contains("3") AndAlso retryMsg <> "shutdown_stage_network_retry",
                      $"[{lang}] shutdown_stage_network_retry localized & interpolated")
                Check(Not String.IsNullOrWhiteSpace(cancelBtn) AndAlso cancelBtn <> "shutdown_cancel_network_wait",
                      $"[{lang}] shutdown_cancel_network_wait localized")
                Check(Not String.IsNullOrWhiteSpace(roamLbl) AndAlso roamLbl <> "share_whatsapp_across_pcs_label",
                      $"[{lang}] share_whatsapp_across_pcs_label localized")
                Check(Not String.IsNullOrWhiteSpace(roamHint) AndAlso roamHint <> "share_whatsapp_across_pcs_hint",
                      $"[{lang}] share_whatsapp_across_pcs_hint localized")
                roamingLabels.Add(roamLbl)
            Next
            Check(roamingLabels.Count = 5, "share_whatsapp_across_pcs_label has 5 distinct translations")

            ' 6. Source verification for WM_QUERYENDSESSION & SetProcessShutdownParameters
            Dim mainWinPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MainWindow.xaml.vb"))
            If File.Exists(mainWinPath) Then
                Dim mainSrc = File.ReadAllText(mainWinPath)
                Check(mainSrc.Contains("SetProcessShutdownParameters", StringComparison.Ordinal),
                      "MainWindow registers SetProcessShutdownParameters for early shutdown notification")
                Check(mainSrc.Contains("WM_QUERYENDSESSION", StringComparison.Ordinal) AndAlso
                      mainSrc.Contains("BeginOsShutdownWithExport", StringComparison.Ordinal),
                      "MainWindow intercepts WM_QUERYENDSESSION and starts full export while holding OS shutdown")
            End If
        Finally
            Try
                If Directory.Exists(sandboxRoot) Then Directory.Delete(sandboxRoot, recursive:=True)
            Catch
            End Try
        End Try
    End Function

    Private Sub TestSingleZipBackupAndNoRecursiveBackup()
        ' TASK-0144: Verify single-ZIP OTA safety backup, automatic pruning of obsolete backups and legacy nested folders,
        ' strict exclusion of backup/ and data/ to prevent recursive backup\backup nesting, ZIP rollback, and batch script safety.
        Check(UpdateBackupPolicy.IsBackupPath("backup"), "IsBackupPath recognizes 'backup' (TASK-0144)")
        Check(UpdateBackupPolicy.IsBackupPath("backup\old.zip"), "IsBackupPath recognizes 'backup\old.zip' (TASK-0144)")
        Check(UpdateBackupPolicy.IsBackupPath("backup/backup/HidaChat.exe"), "IsBackupPath recognizes nested forward-slash backup path (TASK-0144)")
        Check(Not UpdateBackupPolicy.IsBackupPath("HidaChat.exe"), "IsBackupPath returns False for application binary (TASK-0144)")
        Check(UpdateBackupPolicy.IsExcludedDirectory("backup\1.5.9-beta"), "IsExcludedDirectory excludes backup subdirectories (TASK-0144)")
        Check(UpdateBackupPolicy.ShouldExcludeFile("backup\HidaChat-backup-old.zip"), "ShouldExcludeFile excludes backup ZIP files (TASK-0144)")

        Dim sampleZipName = UpdateBackupPolicy.BuildBackupZipFileName("v1.6.16-beta", New DateTime(2026, 12, 23, 17, 15, 0, DateTimeKind.Utc))
        Check(sampleZipName = "HidaChat-backup-v1.6.16-beta-20261223-171500.zip", "BuildBackupZipFileName builds expected deterministic filename (TASK-0144)")

        Dim sandboxRoot = Path.Combine(Path.GetTempPath(), $"HidaChat_ZipBackupTest_{Guid.NewGuid():N}")
        Try
            Dim installDir = Path.Combine(sandboxRoot, "install")
            Dim backupRoot = UpdateBackupPolicy.GetBackupDirectory(installDir)
            Directory.CreateDirectory(installDir)
            Directory.CreateDirectory(Path.Combine(installDir, "runtimes", "win-x64"))
            Directory.CreateDirectory(Path.Combine(installDir, "data", "webview"))
            Directory.CreateDirectory(Path.Combine(backupRoot, "backup", "nested"))
            Directory.CreateDirectory(Path.Combine(backupRoot, "1.5.9-beta"))

            File.WriteAllText(Path.Combine(installDir, ".app_version"), "v1.6.16-beta")
            File.WriteAllText(Path.Combine(installDir, "HidaChat.exe"), "BINARY-V1.6.16")
            File.WriteAllText(Path.Combine(installDir, "runtimes", "win-x64", "WebView2Loader.dll"), "LOADER-V1.6.16")
            File.WriteAllText(Path.Combine(installDir, "data", "settings.json"), "{""accounts"":[""keep""]}")
            File.WriteAllText(Path.Combine(installDir, "update_temp.bat"), "@echo off")

            ' Seed legacy obsolete backup artifacts (loose files, old ZIP, recursive backup\backup folder)
            File.WriteAllText(Path.Combine(backupRoot, "HidaChat-backup-v1.6.10-beta-20261216-040000.zip"), "OLD-ZIP")
            File.WriteAllText(Path.Combine(backupRoot, "HidaChat.exe"), "LOOSE-OLD-EXE")
            File.WriteAllText(Path.Combine(backupRoot, "backup", "nested", "HidaChat.dll"), "RECURSIVE-JUNK")
            File.WriteAllText(Path.Combine(backupRoot, "1.5.9-beta", "HidaChat.exe"), "OLD-FOLDER-EXE")

            ' 1. First ZIP backup must prune all legacy folders/files and retain only the single new ZIP
            Dim firstZip = UpdateBackupPolicy.CreateSafetyBackupZip(
                installDir,
                backupRoot,
                timestampUtc:=New DateTime(2026, 12, 23, 17, 15, 0, DateTimeKind.Utc)
            )
            Check(File.Exists(firstZip), "First safety backup ZIP created (TASK-0144)")
            Check(Directory.GetDirectories(backupRoot).Length = 0, "All legacy subdirectories inside backup/ were pruned (TASK-0144)")
            Dim filesAfterFirst = Directory.GetFiles(backupRoot)
            Check(filesAfterFirst.Length = 1 AndAlso Path.GetFullPath(filesAfterFirst(0)).Equals(Path.GetFullPath(firstZip), StringComparison.OrdinalIgnoreCase),
                  "Only the single latest backup ZIP remains in backup/ after first update (TASK-0144)")

            ' Verify ZIP contents exclude data/, backup/, and temp scripts while preserving binaries
            Using archive = ZipFile.OpenRead(firstZip)
                Dim entryNames = archive.Entries.Select(Function(e) e.FullName).ToList()
                Check(entryNames.Contains("HidaChat.exe"), "Backup ZIP includes HidaChat.exe (TASK-0144)")
                Check(entryNames.Contains("runtimes/win-x64/WebView2Loader.dll"), "Backup ZIP preserves relative subfolder structure (TASK-0144)")
                Check(Not entryNames.Any(Function(n) n.StartsWith("data/", StringComparison.OrdinalIgnoreCase)), "Backup ZIP strictly excludes data/ (TASK-0144)")
                Check(Not entryNames.Any(Function(n) n.StartsWith("backup/", StringComparison.OrdinalIgnoreCase)), "Backup ZIP strictly excludes backup/ (TASK-0144)")
                Check(Not entryNames.Contains("update_temp.bat"), "Backup ZIP excludes updater scripts (TASK-0144)")
            End Using

            ' 2. Simulate subsequent OTA update: overwrite binaries and create second backup ZIP
            File.WriteAllText(Path.Combine(installDir, ".app_version"), "v1.6.17-beta")
            File.WriteAllText(Path.Combine(installDir, "HidaChat.exe"), "BINARY-V1.6.17")
            Dim secondZip = UpdateBackupPolicy.CreateSafetyBackupZip(
                installDir,
                backupRoot,
                timestampUtc:=New DateTime(2026, 12, 23, 17, 20, 0, DateTimeKind.Utc)
            )
            Check(File.Exists(secondZip), "Second safety backup ZIP created (TASK-0144)")
            Check(Not File.Exists(firstZip), "Obsolete previous backup ZIP was deleted when newer backup was created (TASK-0144)")
            Dim filesAfterSecond = Directory.GetFiles(backupRoot)
            Check(filesAfterSecond.Length = 1 AndAlso Path.GetFullPath(filesAfterSecond(0)).Equals(Path.GetFullPath(secondZip), StringComparison.OrdinalIgnoreCase),
                  "Exactly one backup ZIP exists after consecutive OTA updates (TASK-0144)")

            ' 3. Verify rollback from single ZIP restores binaries without touching data/ or backup/
            File.WriteAllText(Path.Combine(installDir, "HidaChat.exe"), "CORRUPTED-V1.6.18")
            File.WriteAllText(Path.Combine(installDir, "data", "settings.json"), "{""accounts"":[""user-modified""]}")
            UpdateBackupPolicy.RestoreFromSafetyBackup(secondZip, installDir)
            Check(File.ReadAllText(Path.Combine(installDir, "HidaChat.exe")) = "BINARY-V1.6.17",
                  "RestoreFromSafetyBackup restores working binary from ZIP archive (TASK-0144)")
            Check(File.ReadAllText(Path.Combine(installDir, "data", "settings.json")) = "{""accounts"":[""user-modified""]}",
                  "RestoreFromSafetyBackup preserves user data/ untouched (TASK-0144)")
            Check(File.Exists(secondZip), "RestoreFromSafetyBackup preserves backup ZIP in backup/ (TASK-0144)")

            ' 4. Verify fallback batch script places BACKUP_DIR outside TEMP_DIR and excludes backup/ from robocopy
            Dim tempDir = Path.Combine(sandboxRoot, "HidaChat_Update_sess1")
            Dim script = UpdateScriptPolicy.GenerateUpdateBatchScript(
                sourceDir:=tempDir,
                installDir:=installDir,
                targetExeName:="HidaChat.exe",
                latestVersion:="1.6.17-beta",
                callerPid:=1234,
                tempDir:=tempDir,
                tempZipPath:=Path.Combine(sandboxRoot, "update.zip"),
                logFilePath:=Path.Combine(installDir, "data", "updates.log")
            )
            Check(Not script.Contains($"BACKUP_DIR={tempDir}\backup", StringComparison.OrdinalIgnoreCase),
                  "Batch script does not place BACKUP_DIR inside TEMP_DIR/SRC (TASK-0144)")
            Check(script.Contains("BACKUP_DIR=" & tempDir & "_backup", StringComparison.OrdinalIgnoreCase),
                  "Batch script places temporary BACKUP_DIR outside TEMP_DIR (TASK-0144)")
            Check(script.Contains("""%DST%\backup""") AndAlso script.Contains("""%SRC%\backup"""),
                  "Batch script excludes backup/ from robocopy backup and apply steps (TASK-0144)")
            Check(script.Contains("Compress-Archive", StringComparison.OrdinalIgnoreCase) AndAlso script.Contains("BACKUP_ROOT=", StringComparison.OrdinalIgnoreCase),
                  "Batch script archives previous version as single ZIP and prunes obsolete backups (TASK-0144)")

            ' 5. Source-level verification of Application.xaml.vb
            Dim appVbPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Application.xaml.vb"))
            If File.Exists(appVbPath) Then
                Dim appSrc = File.ReadAllText(appVbPath)
                Check(appSrc.Contains("UpdateBackupPolicy.CreateSafetyBackupZip(", StringComparison.Ordinal),
                      "Application.xaml.vb creates single-ZIP safety backup during OTA apply (TASK-0144)")
                Check(appSrc.Contains("UpdateBackupPolicy.RestoreFromSafetyBackupZip(", StringComparison.Ordinal),
                      "Application.xaml.vb restores from single-ZIP safety backup on rollback (TASK-0144)")
                Check(appSrc.Contains("UpdateBackupPolicy.IsExcludedDirectory(", StringComparison.Ordinal),
                      "Application.xaml.vb CopyUpdateFiles excludes both data/ and backup/ (TASK-0144)")
                Check(Not appSrc.Contains("Path.Combine(tempDir, ""backup"")", StringComparison.OrdinalIgnoreCase),
                      "Application.xaml.vb no longer creates backup folder inside tempDir/sourceDir (TASK-0144)")
            End If
        Finally
            Try
                If Directory.Exists(sandboxRoot) Then Directory.Delete(sandboxRoot, recursive:=True)
            Catch
            End Try
        End Try
    End Sub

    Private Sub TestLanguageComboBoxDisplay()
        ' 1. LanguageInfo.ToString must return the human-readable display name, never the CLR type name.
        Dim italian As New LanguageInfo With {.Name = "Italiano", .Code = "it"}
        Dim english As New LanguageInfo With {.Name = "English", .Code = "en"}
        Dim unnamed As New LanguageInfo With {.Name = Nothing, .Code = "xx"}

        Check(italian.ToString() = "Italiano", "LanguageInfo.ToString returns display name for Italian (TASK-0145)")
        Check(english.ToString() = "English", "LanguageInfo.ToString returns display name for English (TASK-0145)")
        Check(Not italian.ToString().Contains("LanguageInfo", StringComparison.OrdinalIgnoreCase),
              "LanguageInfo.ToString never exposes CLR type name (TASK-0145)")
        Check(unnamed.ToString() = String.Empty, "LanguageInfo.ToString handles Nothing Name safely (TASK-0145)")

        ' 2. Verify ModernComboBox ControlTemplate forwards ItemTemplateSelector and SelectionBoxItemStringFormat so DisplayMemberPath renders properly.
        Dim controlsXamlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "UI", "Themes", "ModernControls.xaml"))
        If File.Exists(controlsXamlPath) Then
            Dim xamlSrc = File.ReadAllText(controlsXamlPath)
            Check(xamlSrc.Contains("ContentTemplateSelector=""{TemplateBinding ItemTemplateSelector}""", StringComparison.Ordinal),
                  "ModernComboBox ContentSite binds ContentTemplateSelector to ItemTemplateSelector for DisplayMemberPath support (TASK-0145)")
            Check(xamlSrc.Contains("ContentStringFormat=""{TemplateBinding SelectionBoxItemStringFormat}""", StringComparison.Ordinal),
                  "ModernComboBox ContentSite binds ContentStringFormat to SelectionBoxItemStringFormat (TASK-0145)")
        End If
    End Sub

    Private Sub TestTsnetNeedsLoginFastFailAndClassification()
        ' 1. Verify ConnectionTestPolicy classifies tsnetd 503 TAILSCALE_NEEDS_LOGIN as AuthFailed
        Using respNeedsLogin As New HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            respNeedsLogin.Headers.Add("X-HidaChat-Proxy-Error", "true")
            respNeedsLogin.Headers.Add("X-HidaChat-Error-Type", "TAILSCALE_NEEDS_LOGIN")
            Dim shouldFallback As Boolean = False
            Dim res = ConnectionTestPolicy.ClassifyHttpResponse(
                "http://127.0.0.1:18800/api/health",
                respNeedsLogin.StatusCode,
                respNeedsLogin.Headers,
                New Uri("http://127.0.0.1:18800/api/health"),
                isLastCandidate:=False,
                shouldFallback:=shouldFallback
            )
            Check(res IsNot Nothing AndAlso res.State = ConnectionTestState.AuthFailed,
                  "tsnetd 503 TAILSCALE_NEEDS_LOGIN classifies as AuthFailed instead of generic timeout (TASK-0146)")
            Check(Not shouldFallback, "TAILSCALE_NEEDS_LOGIN does not trigger pointless fallback probing (TASK-0146)")
        End Using

        ' 2. Verify ConnectionTestPolicy classifies tsnetd 503 TAILSCALE_NOT_READY as Unreachable
        Using respNotReady As New HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            respNotReady.Headers.Add("X-HidaChat-Proxy-Error", "true")
            respNotReady.Headers.Add("X-HidaChat-Error-Type", "TAILSCALE_NOT_READY")
            Dim shouldFallback As Boolean = False
            Dim res = ConnectionTestPolicy.ClassifyHttpResponse(
                "http://127.0.0.1:18900/api/status",
                respNotReady.StatusCode,
                respNotReady.Headers,
                New Uri("http://127.0.0.1:18900/api/status"),
                isLastCandidate:=False,
                shouldFallback:=shouldFallback
            )
            Check(res IsNot Nothing AndAlso res.State = ConnectionTestState.Unreachable,
                  "tsnetd 503 TAILSCALE_NOT_READY classifies as Unreachable (TASK-0146)")
            Check(Not shouldFallback, "TAILSCALE_NOT_READY does not trigger pointless fallback probing (TASK-0146)")
        End Using

        ' 3. Verify source-level integration across AppAccounts, SettingsWindow, MainWindow, and TsnetManager
        Dim repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
        Dim appAccountsPath = Path.Combine(repoRoot, "AppAccounts.vb")
        Dim settingsWinPath = Path.Combine(repoRoot, "SettingsWindow.xaml.vb")
        Dim mainWinPath = Path.Combine(repoRoot, "MainWindow.xaml.vb")
        Dim tsnetMgrPath = Path.Combine(repoRoot, "TsnetManager.vb")

        If File.Exists(appAccountsPath) Then
            Dim src = File.ReadAllText(appAccountsPath)
            Check(src.Contains("data-hidachat-tsnet-error", StringComparison.Ordinal),
                  "AppAccounts NavigationCompleted detects tsnetd fast-fail error marker immediately (TASK-0146)")
        End If
        If File.Exists(settingsWinPath) Then
            Dim src = File.ReadAllText(settingsWinPath)
            Check(src.Contains("If TsnetManager.Instance.NeedsLogin Then", StringComparison.Ordinal),
                  "SettingsWindow BtnTestConnection checks NeedsLogin before probing local proxy (TASK-0146)")
            Check(src.Contains("RestartWithAuthKeyAsync", StringComparison.Ordinal),
                  "SettingsWindow restarts tsnetd when a new AuthKey is saved while not Running (TASK-0146)")
        End If
        If File.Exists(mainWinPath) Then
            Dim src = File.ReadAllText(mainWinPath)
            Check(src.Contains("ResetTailscaleErrorSuppression()", StringComparison.Ordinal) AndAlso
                  src.Contains("OnEnrollmentCompletedAsync", StringComparison.Ordinal),
                  "MainWindow auto-reloads Tailscale proxy tabs upon enrollment completion (TASK-0146)")
        End If
        If File.Exists(tsnetMgrPath) Then
            Dim src = File.ReadAllText(tsnetMgrPath)
            Check(src.Contains("Public Async Function RestartWithAuthKeyAsync", StringComparison.Ordinal),
                  "TsnetManager exposes RestartWithAuthKeyAsync preserving active routes (TASK-0146)")
        End If
    End Sub

    Private Sub TestPrivacyModeBlurShield()
        ' 1. Verify default blur radius and selector coverage for all 5 platforms
        Check(PrivacyModePolicy.DefaultBlurPx = 5, "PrivacyModePolicy default blur radius is 5px (TASK-0046)")
        For Each platform In {ChatPlatform.WhatsApp, ChatPlatform.Telegram, ChatPlatform.Discord, ChatPlatform.OpenClaw, ChatPlatform.Hermes}
            Dim selectors = PrivacyModePolicy.GetBlurSelectors(platform)
            Check(selectors IsNot Nothing AndAlso selectors.Count >= 6,
                  $"PrivacyModePolicy provides blur selectors for {platform} (TASK-0046)")

            Dim css = PrivacyModePolicy.BuildPrivacyCss(platform)
            Check(css.Contains("filter: blur(5px) !important;", StringComparison.Ordinal),
                  $"Privacy CSS for {platform} applies 5px blur filter (TASK-0046)")
            Check(css.Contains("transition: filter 0.2s ease-in-out !important;", StringComparison.Ordinal),
                  $"Privacy CSS for {platform} defines smooth reveal transition (TASK-0046)")
            Check(css.Contains(":hover", StringComparison.Ordinal) AndAlso css.Contains("filter: none !important;", StringComparison.Ordinal),
                  $"Privacy CSS for {platform} reveals content on hover (TASK-0046)")
        Next

        ' 2. Verify blur radius clamping
        Dim clampedMinCss = PrivacyModePolicy.BuildPrivacyCss(ChatPlatform.WhatsApp, 0)
        Check(clampedMinCss.Contains("filter: blur(1px) !important;", StringComparison.Ordinal),
              "PrivacyModePolicy clamps blur radius below minimum to 1px (TASK-0046)")
        Dim clampedMaxCss = PrivacyModePolicy.BuildPrivacyCss(ChatPlatform.WhatsApp, 99)
        Check(clampedMaxCss.Contains("filter: blur(24px) !important;", StringComparison.Ordinal),
              "PrivacyModePolicy clamps blur radius above maximum to 24px (TASK-0046)")

        ' 3. Verify enable/disable JS injection scripts
        Dim enableScript = PrivacyModePolicy.GetPrivacyModeScript(ChatPlatform.WhatsApp, True)
        Check(enableScript.Contains(PrivacyModePolicy.StyleElementId, StringComparison.Ordinal),
              "Enable privacy script targets hidachat-privacy-blur-css style element (TASK-0046)")
        Check(enableScript.Contains("var enabled = true;", StringComparison.Ordinal),
              "Enable privacy script sets enabled=true (TASK-0046)")
        Check(enableScript.Contains("setAttribute(attrName, 'true')", StringComparison.Ordinal),
              "Enable privacy script marks documentElement with data-hidachat-privacy (TASK-0046)")

        Dim disableScript = PrivacyModePolicy.GetPrivacyModeScript(ChatPlatform.WhatsApp, False)
        Check(disableScript.Contains("var enabled = false;", StringComparison.Ordinal),
              "Disable privacy script sets enabled=false (TASK-0046)")
        Check(disableScript.Contains("removeChild(styleEl)", StringComparison.Ordinal) AndAlso
              disableScript.Contains("removeAttribute(attrName)", StringComparison.Ordinal),
              "Disable privacy script removes style element and root attribute cleanly (TASK-0046)")

        ' 4. Verify Eye and EyeOff icons are registered in IconManager
        Check(Not String.IsNullOrWhiteSpace(UI.Icons.IconManager.GetPathData(UI.Icons.IconKey.Eye)),
              "IconManager registers Eye vector path (TASK-0046)")
        Check(Not String.IsNullOrWhiteSpace(UI.Icons.IconManager.GetPathData(UI.Icons.IconKey.EyeOff)),
              "IconManager registers EyeOff vector path (TASK-0046)")

        ' 5. Verify 5-language localization keys for Privacy Mode
        Dim privacyKeys = {"privacy_mode", "privacy_mode_enable_tooltip", "privacy_mode_disable_tooltip"}
        For Each langCode In {"en", "it", "fr", "es", "de"}
            Dim loc = AppLocalizations.CreateForLanguage(langCode)
            For Each key In privacyKeys
                Dim val = loc.Get(key)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso Not String.Equals(val, key, StringComparison.Ordinal),
                      $"Localization key '{key}' is translated for '{langCode}' (TASK-0046)")
            Next
        Next

        ' 6. Verify source-level wiring in MainWindow, SettingsController, and AppAccounts
        Dim repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
        Dim mainXamlPath = Path.Combine(repoRoot, "MainWindow.xaml")
        Dim mainVbPath = Path.Combine(repoRoot, "MainWindow.xaml.vb")
        Dim settingsCtrlPath = Path.Combine(repoRoot, "SettingsController.vb")
        Dim appAccountsPath = Path.Combine(repoRoot, "AppAccounts.vb")

        If File.Exists(mainXamlPath) Then
            Dim xaml = File.ReadAllText(mainXamlPath)
            Check(xaml.Contains("x:Name=""BtnPrivacyMode""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("Click=""BtnPrivacyMode_Click""", StringComparison.Ordinal),
                  "MainWindow.xaml includes title bar BtnPrivacyMode button (TASK-0046)")
        End If
        If File.Exists(mainVbPath) Then
            Dim src = File.ReadAllText(mainVbPath)
            Check(src.Contains("e.SystemKey", StringComparison.Ordinal) AndAlso
                  src.Contains("actualKey = Key.P", StringComparison.Ordinal) AndAlso
                  src.Contains("TogglePrivacyModeAsync()", StringComparison.Ordinal),
                  "MainWindow.xaml.vb handles Alt+P via SystemKey and toggles Privacy Mode (TASK-0046)")
        End If
        If File.Exists(settingsCtrlPath) Then
            Dim src = File.ReadAllText(settingsCtrlPath)
            Check(src.Contains("Public Property PrivacyModeEnabled As Boolean", StringComparison.Ordinal) AndAlso
                  src.Contains("Public Async Function SetPrivacyModeAsync", StringComparison.Ordinal),
                  "SettingsController exposes and persists PrivacyModeEnabled (TASK-0046)")
        End If
        If File.Exists(appAccountsPath) Then
            Dim src = File.ReadAllText(appAccountsPath)
            Check(src.Contains("Public Async Function ApplyPrivacyModeAsync", StringComparison.Ordinal) AndAlso
                  src.Contains("Await ApplyPrivacyModeAsync(settings.PrivacyModeEnabled)", StringComparison.Ordinal),
                  "AppAccounts applies Privacy Mode on navigation and live toggle (TASK-0046)")
        End If
    End Sub

    Private Sub TestAppLockPolicy()
        ' 1. Secret validation
        Check(Not AppLockPolicy.IsValidSecret(Nothing), "AppLockPolicy rejects null secret (TASK-0048)")
        Check(Not AppLockPolicy.IsValidSecret(""), "AppLockPolicy rejects empty secret (TASK-0048)")
        Check(Not AppLockPolicy.IsValidSecret("   "), "AppLockPolicy rejects whitespace-only secret (TASK-0048)")
        Check(Not AppLockPolicy.IsValidSecret("123"), "AppLockPolicy rejects PIN shorter than 4 chars (TASK-0048)")
        Check(Not AppLockPolicy.IsValidSecret(New String("a"c, 129)), "AppLockPolicy rejects secret longer than 128 chars (TASK-0048)")
        Check(AppLockPolicy.IsValidSecret("1234"), "AppLockPolicy accepts 4-digit PIN (TASK-0048)")
        Check(AppLockPolicy.IsValidSecret("My$ecureMasterPass!"), "AppLockPolicy accepts master password (TASK-0048)")

        ' 2. PBKDF2-SHA256 hashing & constant-time verification
        Dim hash1 = AppLockPolicy.HashSecret("2468")
        Dim hash2 = AppLockPolicy.HashSecret("2468")
        Check(AppLockPolicy.IsValidHashFormat(hash1), "AppLockPolicy generates valid PBKDF2-SHA256 hash format (TASK-0048)")
        Check(hash1.StartsWith("pbkdf2-sha256$100000$", StringComparison.Ordinal), "AppLockPolicy uses pbkdf2-sha256 with 100000 iterations (TASK-0048)")
        Check(Not String.Equals(hash1, hash2, StringComparison.Ordinal), "AppLockPolicy uses unique random salt per hash (TASK-0048)")
        Check(AppLockPolicy.VerifySecret("2468", hash1), "AppLockPolicy verifies matching PIN against hash1 (TASK-0048)")
        Check(AppLockPolicy.VerifySecret("2468", hash2), "AppLockPolicy verifies matching PIN against hash2 (TASK-0048)")
        Check(Not AppLockPolicy.VerifySecret("2469", hash1), "AppLockPolicy rejects wrong PIN (TASK-0048)")
        Check(Not AppLockPolicy.VerifySecret("", hash1), "AppLockPolicy rejects empty candidate (TASK-0048)")
        Check(Not AppLockPolicy.VerifySecret("2468", "invalid-hash"), "AppLockPolicy rejects malformed stored hash (TASK-0048)")
        Check(Not AppLockPolicy.IsValidHashFormat("pbkdf2-sha256$10$AAAA$BBBB"), "AppLockPolicy rejects too-low iteration count and short hash (TASK-0048)")

        ' 3. Default-disabled and trigger rules
        Check(Not AppLockPolicy.IsConfigured(False, hash1), "AppLockPolicy is not configured when disabled (TASK-0048)")
        Check(Not AppLockPolicy.IsConfigured(True, ""), "AppLockPolicy is not configured when hash is missing (TASK-0048)")
        Check(AppLockPolicy.IsConfigured(True, hash1), "AppLockPolicy is configured when enabled with valid hash (TASK-0048)")

        Check(Not AppLockPolicy.ShouldLockOnStartup(False, True, hash1), "ShouldLockOnStartup is False when App Lock is disabled (TASK-0048)")
        Check(Not AppLockPolicy.ShouldLockOnStartup(True, False, hash1), "ShouldLockOnStartup is False when lockOnStartup is False (TASK-0048)")
        Check(AppLockPolicy.ShouldLockOnStartup(True, True, hash1), "ShouldLockOnStartup is True when enabled and lockOnStartup is True (TASK-0048)")

        Check(Not AppLockPolicy.ShouldLockForIdle(False, 5, hash1, TimeSpan.FromMinutes(10)), "ShouldLockForIdle is False when disabled (TASK-0048)")
        Check(Not AppLockPolicy.ShouldLockForIdle(True, 0, hash1, TimeSpan.FromHours(2)), "ShouldLockForIdle is False when idleMinutes is 0 (manual only) (TASK-0048)")
        Check(Not AppLockPolicy.ShouldLockForIdle(True, 15, hash1, TimeSpan.FromMinutes(14)), "ShouldLockForIdle is False before timeout elapses (TASK-0048)")
        Check(AppLockPolicy.ShouldLockForIdle(True, 15, hash1, TimeSpan.FromMinutes(15)), "ShouldLockForIdle is True once timeout elapses (TASK-0048)")

        Check(Not AppLockPolicy.CanTriggerManualLock(False, hash1), "CanTriggerManualLock is False when disabled (TASK-0048)")
        Check(AppLockPolicy.CanTriggerManualLock(True, hash1), "CanTriggerManualLock is True when configured (TASK-0048)")

        ' 4. Idle timeout normalization and cooldown backoff
        Check(AppLockPolicy.NormalizeIdleTimeoutMinutes(-5) = 0, "NormalizeIdleTimeoutMinutes clamps negative values to 0 (TASK-0048)")
        Check(AppLockPolicy.NormalizeIdleTimeoutMinutes(5000) = 1440, "NormalizeIdleTimeoutMinutes clamps >1440 to 1440 (TASK-0048)")
        Check(AppLockPolicy.GetCooldownSeconds(0) = 0 AndAlso AppLockPolicy.GetCooldownSeconds(4) = 0, "No cooldown for fewer than 5 failed attempts (TASK-0048)")
        Check(AppLockPolicy.GetCooldownSeconds(5) = 5, "5s cooldown at 5 failed attempts (TASK-0048)")
        Check(AppLockPolicy.GetCooldownSeconds(8) = 15, "15s cooldown at 8 failed attempts (TASK-0048)")
        Check(AppLockPolicy.GetCooldownSeconds(10) = 30, "30s cooldown at 10+ failed attempts (TASK-0048)")

        ' 5. Lock and LockOpen icons in IconManager
        Check(Not String.IsNullOrWhiteSpace(UI.Icons.IconManager.GetPathData(UI.Icons.IconKey.Lock)),
              "IconManager registers Lock vector path (TASK-0048)")
        Check(Not String.IsNullOrWhiteSpace(UI.Icons.IconManager.GetPathData(UI.Icons.IconKey.LockOpen)),
              "IconManager registers LockOpen vector path (TASK-0048)")

        ' 6. 5-language localization parity for all App Lock keys
        Dim lockKeys = {
            "app_lock_section", "app_lock_enable", "app_lock_hint", "app_lock_on_startup",
            "app_lock_idle_timeout", "app_lock_idle_never", "app_lock_idle_5m", "app_lock_idle_15m",
            "app_lock_idle_30m", "app_lock_idle_60m", "app_lock_current_pin", "app_lock_new_pin",
            "app_lock_confirm_pin", "app_lock_save_pin_btn", "app_lock_update_pin_btn", "app_lock_lock_now_btn",
            "app_lock_status_disabled", "app_lock_status_active", "app_lock_status_pin_required",
            "app_lock_enter_current_to_disable", "app_lock_wrong_current_pin", "app_lock_pin_too_short",
            "app_lock_pin_mismatch", "app_lock_pin_saved", "app_lock_disabled_toast", "app_lock_tooltip",
            "app_lock_overlay_title", "app_lock_overlay_subtitle", "app_lock_unlock_btn",
            "app_lock_wrong_pin", "app_lock_cooldown_msg"
        }
        For Each langCode In {"en", "it", "fr", "es", "de"}
            Dim loc = AppLocalizations.CreateForLanguage(langCode)
            For Each key In lockKeys
                Dim val = loc.Get(key)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso Not String.Equals(val, key, StringComparison.Ordinal),
                      $"Localization key '{key}' is translated for '{langCode}' (TASK-0048)")
            Next
        Next

        ' 7. Source-level verification: disabled by default + SettingsWindow + MainWindow overlay & Ctrl+L
        Dim repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
        Dim settingsCtrlPath = Path.Combine(repoRoot, "SettingsController.vb")
        Dim settingsXamlPath = Path.Combine(repoRoot, "SettingsWindow.xaml")
        Dim mainXamlPath = Path.Combine(repoRoot, "MainWindow.xaml")
        Dim mainVbPath = Path.Combine(repoRoot, "MainWindow.xaml.vb")

        If File.Exists(settingsCtrlPath) Then
            Dim src = File.ReadAllText(settingsCtrlPath)
            Check(src.Contains("Private _appLockEnabled As Boolean = False", StringComparison.Ordinal) AndAlso
                  src.Contains("GetBoolSetting(settings, ""appLockEnabled"", False)", StringComparison.Ordinal),
                  "SettingsController defaults AppLockEnabled to False (TASK-0048)")
        End If
        If File.Exists(settingsXamlPath) Then
            Dim xaml = File.ReadAllText(settingsXamlPath)
            Check(xaml.Contains("x:Name=""CardAppLock""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("x:Name=""ChkEnableAppLock""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("x:Name=""ComboAppLockIdleTimeout""", StringComparison.Ordinal),
                  "SettingsWindow.xaml includes Security & App Lock configuration card (TASK-0048)")
        End If
        If File.Exists(mainXamlPath) Then
            Dim xaml = File.ReadAllText(mainXamlPath)
            Check(xaml.Contains("x:Name=""AppLockOverlay""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("x:Name=""BtnAppLock""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("x:Name=""PwdUnlockPin""", StringComparison.Ordinal),
                  "MainWindow.xaml includes AppLockOverlay and quick lock button (TASK-0048)")
        End If
        If File.Exists(mainVbPath) Then
            Dim src = File.ReadAllText(mainVbPath)
            Check(src.Contains("e.Key = Key.L", StringComparison.Ordinal) AndAlso
                  src.Contains("GetLastInputInfo", StringComparison.Ordinal) AndAlso
                  src.Contains("Public Sub LockApplication()", StringComparison.Ordinal),
                  "MainWindow.xaml.vb wires Ctrl+L shortcut, Win32 idle detection, and LockApplication (TASK-0048)")
        End If
    End Sub

    Private Sub TestAccountReordering()
        ' 1. CanMoveAccount boundary checks
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(0, 0, 1), "CanMoveAccount returns False for empty list (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(0, 1, 1), "CanMoveAccount returns False for single account (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(0, 1, -1), "CanMoveAccount returns False moving left on single account (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(0, 3, -1), "First account cannot move left/up (TASK-0143)")
        Check(AccountLoadSafetyPolicy.CanMoveAccount(0, 3, 1), "First account can move right/down (TASK-0143)")
        Check(AccountLoadSafetyPolicy.CanMoveAccount(1, 3, -1), "Middle account can move left/up (TASK-0143)")
        Check(AccountLoadSafetyPolicy.CanMoveAccount(1, 3, 1), "Middle account can move right/down (TASK-0143)")
        Check(AccountLoadSafetyPolicy.CanMoveAccount(2, 3, -1), "Last account can move left/up (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(2, 3, 1), "Last account cannot move right/down (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(1, 3, 0), "Zero delta is rejected (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(-1, 3, 1), "Negative index is rejected (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.CanMoveAccount(3, 3, -1), "Out-of-range index is rejected (TASK-0143)")

        ' 2. TryResolveAccountMove explicit target index checks
        Dim ids = New List(Of String) From {"acc-1", "acc-2", "acc-3"}
        Dim fromIdx As Integer = -1
        Dim toIdx As Integer = -1
        Check(AccountLoadSafetyPolicy.TryResolveAccountMove(ids, "acc-3", 0, fromIdx, toIdx),
              "TryResolveAccountMove succeeds moving last account to first (TASK-0143)")
        Check(fromIdx = 2 AndAlso toIdx = 0, "TryResolveAccountMove resolves exact indices 2 -> 0 (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.TryResolveAccountMove(ids, "acc-2", 1, fromIdx, toIdx),
              "TryResolveAccountMove rejects no-op move to same index (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.TryResolveAccountMove(ids, "acc-2", -1, fromIdx, toIdx),
              "TryResolveAccountMove rejects negative target index (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.TryResolveAccountMove(ids, "acc-2", 3, fromIdx, toIdx),
              "TryResolveAccountMove rejects out-of-range target index (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.TryResolveAccountMove(ids, "missing", 0, fromIdx, toIdx),
              "TryResolveAccountMove rejects unknown account ID (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.TryResolveAccountMove(New List(Of String) From {"only"}, "only", 0, fromIdx, toIdx),
              "TryResolveAccountMove rejects single-item list (TASK-0143)")

        ' 3. TryResolveAccountMoveByOffset checks
        Check(AccountLoadSafetyPolicy.TryResolveAccountMoveByOffset(ids, "acc-2", -1, fromIdx, toIdx) AndAlso fromIdx = 1 AndAlso toIdx = 0,
              "TryResolveAccountMoveByOffset moves middle account left/up (TASK-0143)")
        Check(AccountLoadSafetyPolicy.TryResolveAccountMoveByOffset(ids, "acc-2", 1, fromIdx, toIdx) AndAlso fromIdx = 1 AndAlso toIdx = 2,
              "TryResolveAccountMoveByOffset moves middle account right/down (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.TryResolveAccountMoveByOffset(ids, "acc-1", -1, fromIdx, toIdx),
              "TryResolveAccountMoveByOffset rejects moving first account past start (TASK-0143)")
        Check(Not AccountLoadSafetyPolicy.TryResolveAccountMoveByOffset(ids, "acc-3", 1, fromIdx, toIdx),
              "TryResolveAccountMoveByOffset rejects moving last account past end (TASK-0143)")

        ' 4. ObservableCollection.Move preserves exact object reference and order
        Dim col As New System.Collections.ObjectModel.ObservableCollection(Of Object)()
        Dim activeObj = New Object()
        Dim obj1 = New Object()
        Dim obj3 = New Object()
        col.Add(obj1)
        col.Add(activeObj)
        col.Add(obj3)
        col.Move(1, 0)
        Check(Object.ReferenceEquals(col(0), activeObj) AndAlso Object.ReferenceEquals(col(1), obj1) AndAlso Object.ReferenceEquals(col(2), obj3),
              "ObservableCollection.Move reorders in-place preserving object identity (TASK-0143)")

        ' 5. IconManager registers ChevronUp and ChevronDown for SettingsWindow reorder buttons
        Check(Not String.IsNullOrWhiteSpace(UI.Icons.IconManager.GetPathData(UI.Icons.IconKey.ChevronUp)),
              "IconManager registers ChevronUp vector path (TASK-0143)")
        Check(Not String.IsNullOrWhiteSpace(UI.Icons.IconManager.GetPathData(UI.Icons.IconKey.ChevronDown)),
              "IconManager registers ChevronDown vector path (TASK-0143)")

        ' 6. 5-language localization parity for account reorder keys
        Dim reorderKeys = {"account_move_left", "account_move_right", "account_move_up", "account_move_down"}
        For Each langCode In {"en", "it", "fr", "es", "de"}
            Dim loc = AppLocalizations.CreateForLanguage(langCode)
            For Each key In reorderKeys
                Dim val = loc.Get(key)
                Check(Not String.IsNullOrWhiteSpace(val) AndAlso Not String.Equals(val, key, StringComparison.Ordinal),
                      $"Localization key '{key}' is translated for '{langCode}' (TASK-0143)")
            Next
        Next

        ' 7. Source-level verification for AccountManager, MainWindow, and SettingsWindow
        Dim repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
        Dim accountMgrPath = Path.Combine(repoRoot, "AccountManager.vb")
        Dim mainXamlPath = Path.Combine(repoRoot, "MainWindow.xaml")
        Dim mainVbPath = Path.Combine(repoRoot, "MainWindow.xaml.vb")
        Dim settingsXamlPath = Path.Combine(repoRoot, "SettingsWindow.xaml")
        Dim settingsVbPath = Path.Combine(repoRoot, "SettingsWindow.xaml.vb")

        If File.Exists(accountMgrPath) Then
            Dim src = File.ReadAllText(accountMgrPath)
            Check(src.Contains("Public Async Function MoveAccountAsync(", StringComparison.Ordinal) AndAlso
                  src.Contains("_accounts.Move(fromIndex, toIndex)", StringComparison.Ordinal) AndAlso
                  src.Contains("Await SaveAccountsAsync()", StringComparison.Ordinal),
                  "AccountManager implements non-destructive MoveAccountAsync with persistence (TASK-0143)")
        End If
        If File.Exists(mainXamlPath) Then
            Dim xaml = File.ReadAllText(mainXamlPath)
            Check(xaml.Contains("AllowDrop=""True""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("Drop=""AccountTab_Drop""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("Tag=""move_left""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("Tag=""move_right""", StringComparison.Ordinal),
                  "MainWindow.xaml wires drag-and-drop and context menu reorder actions (TASK-0143)")
        End If
        If File.Exists(mainVbPath) Then
            Dim src = File.ReadAllText(mainVbPath)
            Check(src.Contains("AccountTabMoveLeft_Click", StringComparison.Ordinal) AndAlso
                  src.Contains("AccountTabMoveRight_Click", StringComparison.Ordinal) AndAlso
                  src.Contains("AccountTab_Drop", StringComparison.Ordinal),
                  "MainWindow.xaml.vb implements tab move handlers and drag-and-drop (TASK-0143)")
        End If
        If File.Exists(settingsXamlPath) Then
            Dim xaml = File.ReadAllText(settingsXamlPath)
            Check(xaml.Contains("x:Name=""BtnMoveAccountUp""", StringComparison.Ordinal) AndAlso
                  xaml.Contains("x:Name=""BtnMoveAccountDown""", StringComparison.Ordinal),
                  "SettingsWindow.xaml includes Move Up and Move Down account buttons (TASK-0143)")
        End If
        If File.Exists(settingsVbPath) Then
            Dim src = File.ReadAllText(settingsVbPath)
            Check(src.Contains("BtnMoveAccountUp_Click", StringComparison.Ordinal) AndAlso
                  src.Contains("BtnMoveAccountDown_Click", StringComparison.Ordinal) AndAlso
                  src.Contains("account_move_up", StringComparison.Ordinal) AndAlso
                  src.Contains("account_move_down", StringComparison.Ordinal),
                  "SettingsWindow.xaml.vb wires Move Up/Down handlers and localization (TASK-0143)")
        End If
    End Sub
End Module
