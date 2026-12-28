Option Strict On
Option Explicit On

Imports System
Imports System.Collections.Generic
Imports System.Net
Imports System.Net.Http
Imports System.Net.Http.Headers
Imports System.Net.Sockets
Imports System.Threading
Imports System.Threading.Tasks

''' <summary>
''' Categorizes the outcome of a platform connection test by distinguishing reachability,
''' authentication, TLS verification, timeout, and backend service availability (TASK-0083).
''' </summary>
Public Enum ConnectionTestState
    Online = 0
    AuthFailed = 1
    ServiceUnavailable = 2
    Unreachable = 3
    Timeout = 4
    TlsError = 5
End Enum

''' <summary>
''' Represents the structured diagnostic result of a connection test probe.
''' </summary>
Public NotInheritable Class ConnectionTestResult
    Public Property State As ConnectionTestState = ConnectionTestState.Unreachable
    Public Property StatusCode As Integer = 0
    Public Property EndpointUrl As String = String.Empty
    Public Property Detail As String = String.Empty
    Public Property StatusText As String = String.Empty
    Public Property TooltipText As String = String.Empty

    Public ReadOnly Property IsOnline As Boolean
        Get
            Return State = ConnectionTestState.Online
        End Get
    End Property
End Class

''' <summary>
''' Pure, unit-testable policy for AI gateway and platform connection probing:
''' selects platform-appropriate endpoints, attaches Bearer/local proxy credentials,
''' classifies HTTP status codes and transport failures, and formats localized feedback (TASK-0083).
''' </summary>
Public Module ConnectionTestPolicy

    ''' <summary>
    ''' Normalizes a configured server or local proxy URL into an absolute HTTP/HTTPS URI.
    ''' Returns Nothing if the input is empty or invalid.
    ''' </summary>
    Public Function NormalizeBaseUrl(rawUrl As String) As Uri
        If String.IsNullOrWhiteSpace(rawUrl) Then Return Nothing

        Dim trimmed = rawUrl.Trim()
        If Not trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) AndAlso
           Not trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) Then
            If trimmed.Contains("://") Then Return Nothing
            trimmed = "http://" & trimmed
        End If

        Dim parsed As Uri = Nothing
        If Not Uri.TryCreate(trimmed, UriKind.Absolute, parsed) Then Return Nothing
        If parsed.Scheme <> Uri.UriSchemeHttp AndAlso parsed.Scheme <> Uri.UriSchemeHttps Then Return Nothing
        If String.IsNullOrWhiteSpace(parsed.Host) Then Return Nothing

        Return parsed
    End Function

    ''' <summary>
    ''' Appends a probe path suffix to the normalized base URI while preserving any configured subpath.
    ''' </summary>
    Private Function BuildProbeUri(baseUri As Uri, suffixPath As String) As String
        Dim builder As New UriBuilder(baseUri) With {
            .Fragment = String.Empty
        }

        Dim cleanSuffix = "/" & suffixPath.Trim("/"c)
        Dim basePath = If(builder.Path, "/").TrimEnd("/"c)

        If String.IsNullOrEmpty(basePath) OrElse basePath = "/" Then
            builder.Path = cleanSuffix
        ElseIf basePath.EndsWith(cleanSuffix, StringComparison.OrdinalIgnoreCase) Then
            builder.Path = basePath
        Else
            builder.Path = basePath & cleanSuffix
        End If

        Return builder.Uri.AbsoluteUri
    End Function

    ''' <summary>
    ''' Returns ordered candidate probe URLs appropriate for the target platform.
    ''' Health/status endpoints are probed before root fallback so SPA shells do not mask backend errors.
    ''' </summary>
    Public Function GetProbeUrls(platform As ChatPlatform, baseTargetUrl As String) As IReadOnlyList(Of String)
        Dim results As New List(Of String)()
        Dim baseUri = NormalizeBaseUrl(baseTargetUrl)
        If baseUri Is Nothing Then Return results

        Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Dim addUnique As Action(Of String) = Sub(url)
            If Not String.IsNullOrWhiteSpace(url) AndAlso seen.Add(url) Then
                results.Add(url)
            End If
        End Sub

        Select Case platform
            Case ChatPlatform.Hermes
                addUnique(BuildProbeUri(baseUri, "/api/status"))
                addUnique(BuildProbeUri(baseUri, "/api/health"))
                addUnique(baseUri.AbsoluteUri)
            Case ChatPlatform.OpenClaw
                addUnique(BuildProbeUri(baseUri, "/api/health"))
                addUnique(BuildProbeUri(baseUri, "/health"))
                addUnique(baseUri.AbsoluteUri)
            Case Else
                addUnique(baseUri.AbsoluteUri)
        End Select

        Return results
    End Function

    ''' <summary>
    ''' Returns True when the configured Bearer token should be attached to the connection probe request.
    ''' Applies uniformly to all local-proxy / AI gateway platforms (both OpenClaw and Hermes).
    ''' </summary>
    Public Function ShouldAttachBearerToken(platformDef As PlatformDefinition, authToken As String, requestUriStr As String) As Boolean
        If platformDef Is Nothing Then Return False
        If Not (platformDef.RequiresLocalProxy OrElse platformDef.IsAiGateway) Then Return False
        If String.IsNullOrWhiteSpace(authToken) Then Return False
        If LocalAuthPolicy.IsAuthenticationEndpoint(requestUriStr) Then Return False
        Return True
    End Function

    ''' <summary>
    ''' Creates an HTTP GET probe request with required local proxy and Bearer authorization headers.
    ''' </summary>
    Public Function CreateProbeRequest(
        probeUrl As String,
        platformDef As PlatformDefinition,
        authToken As String,
        localToken As String
    ) As HttpRequestMessage
        Dim req As New HttpRequestMessage(HttpMethod.Get, probeUrl)

        If Not String.IsNullOrEmpty(localToken) Then
            req.Headers.TryAddWithoutValidation("X-HidaChat-Local-Token", localToken)
        End If

        If ShouldAttachBearerToken(platformDef, authToken, probeUrl) Then
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {authToken.Trim()}")
        End If

        Return req
    End Function

    ''' <summary>
    ''' Classifies an HTTP response into Online, AuthFailed, ServiceUnavailable, Unreachable, or TlsError.
    ''' Sets shouldFallback to True only when an intermediate probe path returned 404/405 and another candidate exists.
    ''' </summary>
    Public Function ClassifyHttpResponse(
        probeUrl As String,
        statusCode As HttpStatusCode,
        headers As HttpResponseHeaders,
        finalRequestUri As Uri,
        isLastCandidate As Boolean,
        ByRef shouldFallback As Boolean
    ) As ConnectionTestResult
        shouldFallback = False
        Dim code = CInt(statusCode)

        Dim tlsErrorDetail As String = Nothing
        If TlsCertificatePolicy.IsTlsProxyResponse(headers, statusCode, tlsErrorDetail) Then
            Return New ConnectionTestResult With {
                .State = ConnectionTestState.TlsError,
                .StatusCode = code,
                .EndpointUrl = probeUrl,
                .Detail = If(String.IsNullOrWhiteSpace(tlsErrorDetail), "SSL/TLS certificate verification failed.", tlsErrorDetail)
            }
        End If

        If headers IsNot Nothing AndAlso headers.Contains("X-HidaChat-Proxy-Error") Then
            Dim proxyErrType As String = String.Empty
            Dim typeValues As IEnumerable(Of String) = Nothing
            If headers.TryGetValues("X-HidaChat-Error-Type", typeValues) AndAlso typeValues IsNot Nothing Then
                proxyErrType = String.Join(",", typeValues).Trim()
            End If

            If String.Equals(proxyErrType, "TAILSCALE_NEEDS_LOGIN", StringComparison.OrdinalIgnoreCase) Then
                Return New ConnectionTestResult With {
                    .State = ConnectionTestState.AuthFailed,
                    .StatusCode = code,
                    .EndpointUrl = probeUrl,
                    .Detail = "Embedded Tailscale node requires authentication (NeedsLogin)."
                }
            End If

            If String.Equals(proxyErrType, "TAILSCALE_NOT_READY", StringComparison.OrdinalIgnoreCase) OrElse code = 502 OrElse code = 504 Then
                Return New ConnectionTestResult With {
                    .State = ConnectionTestState.Unreachable,
                    .StatusCode = code,
                    .EndpointUrl = probeUrl,
                    .Detail = $"Tailscale proxy could not reach destination server (HTTP {code})."
                }
            End If
        End If

        If code = 401 OrElse code = 403 Then
            Return New ConnectionTestResult With {
                .State = ConnectionTestState.AuthFailed,
                .StatusCode = code,
                .EndpointUrl = probeUrl,
                .Detail = $"HTTP {code} ({statusCode})"
            }
        End If

        If code >= 200 AndAlso code <= 299 Then
            If finalRequestUri IsNot Nothing AndAlso
               Not LocalAuthPolicy.IsAuthenticationEndpoint(probeUrl) AndAlso
               LocalAuthPolicy.IsAuthenticationEndpoint(finalRequestUri.AbsoluteUri) Then
                Return New ConnectionTestResult With {
                    .State = ConnectionTestState.AuthFailed,
                    .StatusCode = 401,
                    .EndpointUrl = probeUrl,
                    .Detail = $"Redirected to login endpoint ({finalRequestUri.AbsolutePath})"
                }
            End If

            Return New ConnectionTestResult With {
                .State = ConnectionTestState.Online,
                .StatusCode = code,
                .EndpointUrl = probeUrl,
                .Detail = $"HTTP {code} ({statusCode})"
            }
        End If

        If (code = 404 OrElse code = 405) AndAlso Not isLastCandidate Then
            shouldFallback = True
            Return Nothing
        End If

        Return New ConnectionTestResult With {
            .State = ConnectionTestState.ServiceUnavailable,
            .StatusCode = code,
            .EndpointUrl = probeUrl,
            .Detail = $"HTTP {code} ({statusCode})"
        }
    End Function

    ''' <summary>
    ''' Determines whether an exception hierarchy represents a connection or request timeout.
    ''' </summary>
    Public Function IsTimeoutException(ex As Exception, Optional callerCancelled As Boolean = False) As Boolean
        If ex Is Nothing Then Return False

        Dim cur As Exception = ex
        While cur IsNot Nothing
            If TypeOf cur Is TimeoutException Then
                Return True
            End If
            If TypeOf cur Is OperationCanceledException AndAlso Not callerCancelled Then
                Return True
            End If
            Dim sockEx = TryCast(cur, SocketException)
            If sockEx IsNot Nothing AndAlso sockEx.SocketErrorCode = SocketError.TimedOut Then
                Return True
            End If
            cur = cur.InnerException
        End While

        Return False
    End Function

    ''' <summary>
    ''' Classifies a transport exception into TlsError, Timeout, or Unreachable.
    ''' </summary>
    Public Function ClassifyException(
        probeUrl As String,
        ex As Exception,
        Optional callerCancelled As Boolean = False
    ) As ConnectionTestResult
        Dim tlsDetail As String = Nothing
        If TlsCertificatePolicy.IsTlsFailure(ex, tlsDetail) Then
            Return New ConnectionTestResult With {
                .State = ConnectionTestState.TlsError,
                .EndpointUrl = probeUrl,
                .Detail = If(String.IsNullOrWhiteSpace(tlsDetail), "SSL/TLS certificate verification failed.", tlsDetail)
            }
        End If

        If IsTimeoutException(ex, callerCancelled) Then
            Return New ConnectionTestResult With {
                .State = ConnectionTestState.Timeout,
                .EndpointUrl = probeUrl,
                .Detail = If(ex IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(ex.Message), ex.Message, "Connection timed out.")
            }
        End If

        Dim errMsg = "Connection failed."
        If ex IsNot Nothing Then
            errMsg = If(ex.InnerException IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(ex.InnerException.Message),
                        ex.InnerException.Message,
                        ex.Message)
        End If

        Return New ConnectionTestResult With {
            .State = ConnectionTestState.Unreachable,
            .EndpointUrl = probeUrl,
            .Detail = errMsg
        }
    End Function

    ''' <summary>
    ''' Populates localized StatusText and TooltipText on a ConnectionTestResult.
    ''' </summary>
    Public Function FormatResult(
        result As ConnectionTestResult,
        loc As AppLocalizations,
        Optional timeoutSeconds As Double = 4.0
    ) As ConnectionTestResult
        If result Is Nothing Then
            result = New ConnectionTestResult With {.State = ConnectionTestState.Unreachable}
        End If

        Dim endpointDisplay = If(String.IsNullOrWhiteSpace(result.EndpointUrl), "-", result.EndpointUrl)
        Dim codeStr = If(result.StatusCode > 0, result.StatusCode.ToString(), "?")
        Dim secStr = Math.Max(1, CInt(Math.Round(timeoutSeconds))).ToString()

        Select Case result.State
            Case ConnectionTestState.Online
                result.StatusText = If(loc IsNot Nothing, loc.Get("connection_success"), "✓ Online")
                result.TooltipText = If(loc IsNot Nothing,
                                        loc.Get("connection_tooltip_online", New Dictionary(Of String, String) From {
                                            {"code", codeStr},
                                            {"endpoint", endpointDisplay}
                                        }),
                                        $"Connected successfully (HTTP {codeStr}) via {endpointDisplay}.")

            Case ConnectionTestState.AuthFailed
                result.StatusText = If(loc IsNot Nothing, loc.Get("connection_auth_failed"), "⚠ Authentication Failed")
                result.TooltipText = If(loc IsNot Nothing,
                                        loc.Get("connection_tooltip_auth_failed", New Dictionary(Of String, String) From {
                                            {"code", codeStr},
                                            {"endpoint", endpointDisplay}
                                        }),
                                        $"Authentication rejected (HTTP {codeStr}) at {endpointDisplay}. Check your Auth Token or API Key.")

            Case ConnectionTestState.ServiceUnavailable
                result.StatusText = If(loc IsNot Nothing,
                                       loc.Get("connection_service_error", New Dictionary(Of String, String) From {{"code", codeStr}}),
                                       $"✗ Service Error (HTTP {codeStr})")
                result.TooltipText = If(loc IsNot Nothing,
                                        loc.Get("connection_tooltip_service_error", New Dictionary(Of String, String) From {
                                            {"code", codeStr},
                                            {"endpoint", endpointDisplay}
                                        }),
                                        $"Server reachable at {endpointDisplay}, but the service returned HTTP {codeStr}.")

            Case ConnectionTestState.Timeout
                result.StatusText = If(loc IsNot Nothing, loc.Get("connection_timeout"), "✗ Connection Timed Out")
                result.TooltipText = If(loc IsNot Nothing,
                                        loc.Get("connection_tooltip_timeout", New Dictionary(Of String, String) From {
                                            {"endpoint", endpointDisplay},
                                            {"seconds", secStr}
                                        }),
                                        $"Connection to {endpointDisplay} timed out after {secStr}s.")

            Case ConnectionTestState.TlsError
                result.StatusText = If(loc IsNot Nothing, loc.Get("connection_tls_error"), "✗ SSL/TLS Certificate Error")
                result.TooltipText = If(Not String.IsNullOrWhiteSpace(result.Detail),
                                        result.Detail,
                                        "SSL/TLS certificate verification failed.")

            Case Else
                result.StatusText = If(loc IsNot Nothing, loc.Get("connection_failed"), "✗ Unreachable")
                Dim detailMsg = If(String.IsNullOrWhiteSpace(result.Detail), "Connection refused or host unreachable.", result.Detail)
                result.TooltipText = If(loc IsNot Nothing,
                                        loc.Get("connection_tooltip_unreachable", New Dictionary(Of String, String) From {
                                            {"endpoint", endpointDisplay},
                                            {"error", detailMsg}
                                        }),
                                        $"Unable to reach {endpointDisplay}: {detailMsg}")
        End Select

        Return result
    End Function

    ''' <summary>
    ''' Executes the platform connection test against ordered candidate endpoints using the supplied HttpClient.
    ''' </summary>
    Public Async Function ProbeConnectionAsync(
        client As HttpClient,
        platform As ChatPlatform,
        baseTargetUrl As String,
        authToken As String,
        localToken As String,
        Optional loc As AppLocalizations = Nothing,
        Optional cancellationToken As CancellationToken = Nothing
    ) As Task(Of ConnectionTestResult)
        If client Is Nothing Then Throw New ArgumentNullException(NameOf(client))

        Dim timeoutSeconds = If(client.Timeout.TotalSeconds > 0 AndAlso client.Timeout <> Timeout.InfiniteTimeSpan,
                                client.Timeout.TotalSeconds,
                                4.0)
        Dim probeUrls = GetProbeUrls(platform, baseTargetUrl)
        If probeUrls.Count = 0 Then
            Return FormatResult(New ConnectionTestResult With {
                .State = ConnectionTestState.Unreachable,
                .EndpointUrl = If(baseTargetUrl, String.Empty),
                .Detail = "Invalid or empty server URL."
            }, loc, timeoutSeconds)
        End If

        Dim platformDef = PlatformRegistry.Get(platform)

        For i = 0 To probeUrls.Count - 1
            Dim probeUrl = probeUrls(i)
            Dim isLast = (i = probeUrls.Count - 1)

            Try
                Using req = CreateProbeRequest(probeUrl, platformDef, authToken, localToken)
                    Using response = Await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(False)
                        Dim shouldFallback = False
                        Dim finalUri = response.RequestMessage?.RequestUri
                        Dim classified = ClassifyHttpResponse(probeUrl, response.StatusCode, response.Headers, finalUri, isLast, shouldFallback)
                        If shouldFallback Then
                            Continue For
                        End If
                        Return FormatResult(classified, loc, timeoutSeconds)
                    End Using
                End Using
            Catch ex As Exception
                Dim classified = ClassifyException(probeUrl, ex, cancellationToken.IsCancellationRequested)
                Return FormatResult(classified, loc, timeoutSeconds)
            End Try
        Next

        Return FormatResult(New ConnectionTestResult With {
            .State = ConnectionTestState.Unreachable,
            .EndpointUrl = probeUrls(0),
            .Detail = "No probe endpoint succeeded."
        }, loc, timeoutSeconds)
    End Function

End Module
