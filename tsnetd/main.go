package main

import (
	"bufio"
	"context"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"html/template"
	"log"
	"net"
	"net/http"
	"net/http/httputil"
	"net/url"
	"os"
	"strings"
	"sync"
	"time"

	"tailscale.com/tsnet"
)

type CommandMsg struct {
	Cmd                string `json:"cmd"`
	AccountId          string `json:"accountId,omitempty"`
	Target             string `json:"target,omitempty"`
	LocalToken         string `json:"localToken,omitempty"`
	AuthKey            string `json:"authKey,omitempty"`
	Port               int    `json:"port,omitempty"`
	InsecureSkipVerify bool   `json:"insecureSkipVerify,omitempty"`
	PinnedCertHash     string `json:"pinnedCertHash,omitempty"`
	CaCert             string `json:"caCert,omitempty"`
}

type StatusResp struct {
	NodeState string `json:"nodeState"`
	TailnetIP string `json:"tailnetIP,omitempty"`
	LoginURL  string `json:"loginUrl,omitempty"`
	Error     string `json:"error,omitempty"`
}

type RouteResp struct {
	AccountId string `json:"accountId"`
	LocalPort int    `json:"localPort,omitempty"`
	Success   bool   `json:"success"`
	Error     string `json:"error,omitempty"`
}

type GenericResp struct {
	Status  string `json:"status,omitempty"`
	Success bool   `json:"success"`
	Error   string `json:"error,omitempty"`
}

type RouteEntry struct {
	listener           net.Listener
	server             *http.Server
	port               int
	target             string
	insecureSkipVerify bool
	pinnedCertHash     string
	caCert             string
}

func isTlsCertError(err error) bool {
	if err == nil {
		return false
	}
	var uae x509.UnknownAuthorityError
	var cie x509.CertificateInvalidError
	var hne x509.HostnameError
	if errors.As(err, &uae) || errors.As(err, &cie) || errors.As(err, &hne) {
		return true
	}
	msg := strings.ToLower(err.Error())
	return strings.Contains(msg, "x509:") ||
		strings.Contains(msg, "certificate") ||
		strings.Contains(msg, "tls: failed to verify") ||
		strings.Contains(msg, "cert pinning") ||
		strings.Contains(msg, "pinning mismatch")
}

type retryTransport struct {
	base http.RoundTripper
}

func (rt *retryTransport) RoundTrip(req *http.Request) (*http.Response, error) {
	var resp *http.Response
	var err error
	maxAttempts := 3
	if req.Method != "GET" && req.Method != "HEAD" {
		maxAttempts = 1
	}
	for attempt := 1; attempt <= maxAttempts; attempt++ {
		resp, err = rt.base.RoundTrip(req)
		if err == nil {
			return resp, nil
		}
		if attempt < maxAttempts {
			log.Printf("[tsnetd][proxy] attempt %d to %s failed (%v), retrying in 1s...", attempt, req.URL.String(), err)
			select {
			case <-time.After(1 * time.Second):
			case <-req.Context().Done():
				return nil, req.Context().Err()
			}
		}
	}
	return resp, err
}

var (
	routesMu    sync.Mutex
	routes      = make(map[string]*RouteEntry)
	outMu       sync.Mutex
	tsReady     = make(chan struct{})
	tsReadyOnce sync.Once
)

func writeJSON(v any) {
	outMu.Lock()
	defer outMu.Unlock()
	b, err := json.Marshal(v)
	if err != nil {
		fmt.Fprintf(os.Stderr, "json marshal err: %v\n", err)
		return
	}
	os.Stdout.Write(b)
	os.Stdout.WriteString("\n")
}

func main() {
	stateDir := flag.String("dir", "data/tsnet", "Directory for tsnet state")
	hostname := flag.String("hostname", "hidachat", "Hostname in tailnet")
	authKey := flag.String("authkey", "", "Tailscale auth key")
	flag.Parse()

	log.SetOutput(os.Stderr)
	log.Printf("[tsnetd] Starting with state dir: %s, hostname: %s", *stateDir, *hostname)

	_ = os.MkdirAll(*stateDir, 0755)

	tsServer := &tsnet.Server{
		Dir:      *stateDir,
		Hostname: *hostname,
		AuthKey:  *authKey,
		Logf: func(format string, args ...any) {
			log.Printf("[tsnet] "+format, args...)
		},
	}
	defer tsServer.Close()

	go func() {
		ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
		defer cancel()
		_, err := tsServer.Up(ctx)
		if err != nil {
			log.Printf("[tsnetd] tsServer.Up error: %v", err)
		} else {
			log.Printf("[tsnetd] tsServer.Up succeeded")
		}
		tsReadyOnce.Do(func() { close(tsReady) })
	}()

	scanner := bufio.NewScanner(os.Stdin)
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" {
			continue
		}

		var cmd CommandMsg
		if err := json.Unmarshal([]byte(line), &cmd); err != nil {
			writeJSON(GenericResp{Success: false, Error: "invalid json: " + err.Error()})
			continue
		}

		switch cmd.Cmd {
		case "status":
			handleStatus(tsServer)
		case "add_route":
			handleAddRoute(tsServer, cmd)
		case "remove_route":
			handleRemoveRoute(cmd.AccountId)
		case "shutdown":
			writeJSON(GenericResp{Status: "ok", Success: true})
			log.Printf("[tsnetd] Shutdown requested via command")
			routesMu.Lock()
			for _, r := range routes {
				_ = r.server.Close()
			}
			routesMu.Unlock()
			_ = tsServer.Close()
			os.Exit(0)
		default:
			writeJSON(GenericResp{Success: false, Error: "unknown command: " + cmd.Cmd})
		}
	}

	if err := scanner.Err(); err != nil {
		log.Printf("[tsnetd] Stdin scanner error: %v", err)
	}
}

func handleStatus(ts *tsnet.Server) {
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()

	lc, err := ts.LocalClient()
	if err != nil {
		writeJSON(StatusResp{NodeState: "Stopped", Error: err.Error()})
		return
	}

	st, err := lc.Status(ctx)
	if err != nil {
		writeJSON(StatusResp{NodeState: "Stopped", Error: err.Error()})
		return
	}

	state := string(st.BackendState)
	if state == "" {
		state = "Starting"
	}
	if state == "Running" {
		tsReadyOnce.Do(func() { close(tsReady) })
	}

	var ipStr string
	if len(st.TailscaleIPs) > 0 {
		ipStr = st.TailscaleIPs[0].String()
	}

	loginURL := st.AuthURL

	writeJSON(StatusResp{
		NodeState: state,
		TailnetIP: ipStr,
		LoginURL:  loginURL,
	})
}

func handleAddRoute(ts *tsnet.Server, cmd CommandMsg) {
	if cmd.AccountId == "" || cmd.Target == "" {
		writeJSON(RouteResp{AccountId: cmd.AccountId, Success: false, Error: "missing accountId or target"})
		return
	}

	rawTarget := strings.TrimSpace(cmd.Target)
	if !strings.HasPrefix(rawTarget, "http://") && !strings.HasPrefix(rawTarget, "https://") {
		rawTarget = "http://" + rawTarget
	}

	targetURL, err := url.Parse(rawTarget)
	if err != nil || targetURL.Host == "" {
		writeJSON(RouteResp{AccountId: cmd.AccountId, Success: false, Error: "invalid target url: " + cmd.Target})
		return
	}

	routesMu.Lock()
	defer routesMu.Unlock()

	if existing, ok := routes[cmd.AccountId]; ok {
		if (cmd.Port <= 0 || existing.port == cmd.Port) &&
			strings.EqualFold(existing.target, rawTarget) &&
			existing.insecureSkipVerify == cmd.InsecureSkipVerify &&
			existing.pinnedCertHash == cmd.PinnedCertHash &&
			existing.caCert == cmd.CaCert {
			log.Printf("[tsnetd] Route already active for account %s on 127.0.0.1:%d -> %s", cmd.AccountId, existing.port, cmd.Target)
			writeJSON(RouteResp{
				AccountId: cmd.AccountId,
				LocalPort: existing.port,
				Success:   true,
			})
			return
		}
		_ = existing.server.Close()
		delete(routes, cmd.AccountId)
	}

	var ln net.Listener
	if cmd.Port > 0 {
		for p := cmd.Port; p < cmd.Port+20; p++ {
			ln, err = net.Listen("tcp", fmt.Sprintf("127.0.0.1:%d", p))
			if err == nil {
				break
			}
		}
		if err != nil {
			log.Printf("[tsnetd] preferred port %d range busy (%v), falling back to dynamic port", cmd.Port, err)
			ln, err = net.Listen("tcp", "127.0.0.1:0")
		}
	} else {
		ln, err = net.Listen("tcp", "127.0.0.1:0")
	}

	if err != nil {
		writeJSON(RouteResp{AccountId: cmd.AccountId, Success: false, Error: "listen error: " + err.Error()})
		return
	}

	port := ln.Addr().(*net.TCPAddr).Port

	proxy := httputil.NewSingleHostReverseProxy(targetURL)

	baseTransport := ts.HTTPClient().Transport
	if tr, ok := baseTransport.(*http.Transport); ok {
		trClone := tr.Clone()
		if trClone.TLSClientConfig == nil {
			trClone.TLSClientConfig = &tls.Config{}
		}

		// Standard HTTPS certificate verification by default (TASK-0082)
		// Only disable verification if explicitly instructed via cmd.InsecureSkipVerify
		trClone.TLSClientConfig.InsecureSkipVerify = cmd.InsecureSkipVerify

		// Support custom Root CA certificate (TASK-0082)
		if cmd.CaCert != "" {
			rootCAs, _ := x509.SystemCertPool()
			if rootCAs == nil {
				rootCAs = x509.NewCertPool()
			}
			var caData []byte
			if _, err := os.Stat(cmd.CaCert); err == nil {
				caData, _ = os.ReadFile(cmd.CaCert)
			} else {
				caData = []byte(cmd.CaCert)
			}
			if len(caData) > 0 {
				rootCAs.AppendCertsFromPEM(caData)
				trClone.TLSClientConfig.RootCAs = rootCAs
			}
		}

		// Support certificate pinning via SHA-256 fingerprint (TASK-0082)
		cleanPinned := strings.ToLower(strings.ReplaceAll(strings.ReplaceAll(strings.ReplaceAll(cmd.PinnedCertHash, ":", ""), " ", ""), "-", ""))
		if cleanPinned != "" {
			trClone.TLSClientConfig.VerifyPeerCertificate = func(rawCerts [][]byte, verifiedChains [][]*x509.Certificate) error {
				if len(rawCerts) == 0 {
					return errors.New("tls: peer did not present any certificates")
				}
				hash := sha256.Sum256(rawCerts[0])
				hexHash := hex.EncodeToString(hash[:])
				if !strings.EqualFold(hexHash, cleanPinned) {
					return fmt.Errorf("tls: certificate pinning mismatch (expected %s, got %s)", cleanPinned, hexHash)
				}
				return nil
			}
		}

		// Bound upstream header wait so stalled Tailnet peers cannot hang WebView2 indefinitely.
		trClone.ResponseHeaderTimeout = 15 * time.Second

		proxy.Transport = &retryTransport{base: trClone}
	} else {
		proxy.Transport = &retryTransport{base: baseTransport}
	}

	proxy.ErrorHandler = func(w http.ResponseWriter, r *http.Request, proxyErr error) {
		log.Printf("[tsnetd][proxy] error proxying to %s: %v", targetURL.String(), proxyErr)
		w.Header().Set("X-HidaChat-Proxy-Error", "true")
		if isTlsCertError(proxyErr) {
			w.Header().Set("X-HidaChat-Error-Type", "TLS_CERTIFICATE_ERROR")
			w.Header().Set("X-HidaChat-TLS-Error", proxyErr.Error())
			w.Header().Set("Content-Type", "text/html; charset=utf-8")
			w.WriteHeader(http.StatusBadGateway)
			fmt.Fprintf(w, `<!DOCTYPE html>
<html>
<head>
    <meta charset="utf-8">
    <title>Errore Certificato SSL/TLS</title>
    <style>
        body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; background: #111b21; color: #e9edef; display: flex; align-items: center; justify-content: center; height: 100vh; margin: 0; }
        .box { text-align: center; max-width: 520px; padding: 28px; background: #202c33; border-radius: 8px; border: 1px solid #ef5350; }
        .icon { font-size: 40px; margin-bottom: 12px; color: #ef5350; }
        h2 { font-size: 18px; margin-bottom: 8px; color: #ef5350; }
        p { font-size: 13px; color: #8696a0; line-height: 1.4; word-break: break-word; }
        .err { margin-top: 12px; padding: 8px; background: #111b21; border-radius: 4px; font-family: monospace; font-size: 12px; color: #ff867c; text-align: left; }
    </style>
</head>
<body>
    <div class="box">
        <div class="icon">&#9888;</div>
        <h2>Errore Certificato HTTPS (TLS)</h2>
        <p>Impossibile stabilire una connessione sicura con il server remoto. La verifica del certificato SSL/TLS è fallita.</p>
        <div class="err">%s</div>
    </div>
</body>
</html>`, template.HTMLEscapeString(proxyErr.Error()))
			return
		}

		if strings.Contains(r.Header.Get("Accept"), "text/html") {
			w.Header().Set("Content-Type", "text/html; charset=utf-8")
			w.Header().Set("Retry-After", "2")
			w.WriteHeader(http.StatusBadGateway)
			fmt.Fprint(w, `<!DOCTYPE html>
<html>
<head>
    <meta charset="utf-8">
    <meta http-equiv="refresh" content="2">
    <title>Connessione al servizio...</title>
    <style>
        body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; background: #111b21; color: #e9edef; display: flex; align-items: center; justify-content: center; height: 100vh; margin: 0; }
        .box { text-align: center; max-width: 420px; padding: 24px; }
        .spinner { width: 36px; height: 36px; border: 3px solid rgba(255,255,255,0.2); border-top-color: #00a884; border-radius: 50%; animation: spin 1s linear infinite; margin: 0 auto 16px; }
        @keyframes spin { to { transform: rotate(360deg); } }
        h2 { font-size: 18px; margin-bottom: 8px; }
        p { font-size: 13px; color: #8696a0; line-height: 1.4; }
    </style>
</head>
<body>
    <div class="box">
        <div class="spinner"></div>
        <h2>Connessione alla rete Tailscale in corso...</h2>
        <p>Collegamento al servizio in corso, la pagina si aggiornerà automaticamente.</p>
    </div>
</body>
</html>`)
			return
		}
		http.Error(w, "Bad Gateway (Tailscale tsnet): "+proxyErr.Error(), http.StatusBadGateway)
	}

	origDirector := proxy.Director
	proxy.Director = func(req *http.Request) {
		origDirector(req)
		req.Host = targetURL.Host
		req.Header.Set("X-Forwarded-Host", targetURL.Host)
		req.Header.Set("X-Forwarded-Proto", targetURL.Scheme)
		req.Header.Del("X-HidaChat-Local-Token")

		// Riscrivi Origin per superare i controlli CORS / WebSocket origin check del backend
		if req.Header.Get("Origin") != "" || strings.EqualFold(req.Header.Get("Upgrade"), "websocket") {
			req.Header.Set("Origin", targetURL.Scheme+"://"+targetURL.Host)
		}
	}

	statusFn := func(ctx context.Context) (string, string) {
		return queryBackendState(ctx, ts)
	}
	handler := createProxyHandler(proxy, cmd.LocalToken, port, targetURL, tsReady, statusFn)

	srv := &http.Server{
		Handler: handler,
	}

	go func() {
		if err := srv.Serve(ln); err != nil && err != http.ErrServerClosed {
			log.Printf("[tsnetd] Route server for %s closed: %v", cmd.AccountId, err)
		}
	}()

	routes[cmd.AccountId] = &RouteEntry{
		listener:           ln,
		server:             srv,
		port:               port,
		target:             rawTarget,
		insecureSkipVerify: cmd.InsecureSkipVerify,
		pinnedCertHash:     cmd.PinnedCertHash,
		caCert:             cmd.CaCert,
	}

	log.Printf("[tsnetd] Route added for account %s -> 127.0.0.1:%d -> %s", cmd.AccountId, port, cmd.Target)
	writeJSON(RouteResp{
		AccountId: cmd.AccountId,
		LocalPort: port,
		Success:   true,
	})
}

func handleRemoveRoute(accountId string) {
	routesMu.Lock()
	defer routesMu.Unlock()

	if entry, ok := routes[accountId]; ok {
		_ = entry.server.Close()
		delete(routes, accountId)
		log.Printf("[tsnetd] Route removed for account %s", accountId)
		writeJSON(RouteResp{AccountId: accountId, Success: true})
	} else {
		writeJSON(RouteResp{AccountId: accountId, Success: true})
	}
}

// isAllowedOrigin verifica che l'Origin appartenga all'istanza locale o all'endpoint target atteso.
func isAllowedOrigin(originStr string, proxyPort int, target *url.URL) bool {
	if originStr == "" {
		return true
	}
	u, err := url.Parse(originStr)
	if err != nil {
		return false
	}
	host := u.Hostname()
	if host == "127.0.0.1" || strings.EqualFold(host, "localhost") || host == "::1" {
		p := u.Port()
		if p == fmt.Sprintf("%d", proxyPort) || (p == "" && (proxyPort == 80 || proxyPort == 443)) {
			return true
		}
		return false
	}
	if target != nil && strings.EqualFold(u.Host, target.Host) {
		return true
	}
	return false
}

// checkLocalAuth verifica che la richiesta contenga un token locale valido (header, query o cookie).
func checkLocalAuth(r *http.Request, localToken string) bool {
	if localToken == "" {
		return true
	}
	if r.Header.Get("X-HidaChat-Local-Token") == localToken {
		return true
	}
	if r.URL.Query().Get("__htok") == localToken {
		return true
	}
	if c, err := r.Cookie("__htok"); err == nil && c.Value == localToken {
		return true
	}
	return false
}

// queryBackendState inspects the embedded tsnet backend state and login URL with a short timeout.
func queryBackendState(ctx context.Context, ts *tsnet.Server) (string, string) {
	if ts == nil {
		return "Stopped", ""
	}
	checkCtx, cancel := context.WithTimeout(ctx, 1500*time.Millisecond)
	defer cancel()

	lc, err := ts.LocalClient()
	if err != nil {
		return "Stopped", ""
	}
	st, err := lc.Status(checkCtx)
	if err != nil {
		return "Stopped", ""
	}
	state := string(st.BackendState)
	if state == "" {
		state = "Starting"
	}
	return state, st.AuthURL
}

// writeTsnetUnavailableResponse writes a fast-fail 503 response with machine-readable headers
// and a body marker so HidaChat can immediately show the Tailscale login or status prompt
// instead of hanging indefinitely on an unauthenticated tsnet node.
func writeTsnetUnavailableResponse(w http.ResponseWriter, r *http.Request, errorCode string, errorType string, loginURL string) {
	w.Header().Set("X-HidaChat-Proxy-Error", "true")
	w.Header().Set("X-HidaChat-Error-Type", errorType)
	if loginURL != "" {
		w.Header().Set("X-HidaChat-Login-Url", loginURL)
	}
	w.Header().Set("Cache-Control", "no-store")

	if strings.Contains(r.Header.Get("Accept"), "text/html") || r.Header.Get("Accept") == "" {
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		if errorCode == "not_ready" {
			w.Header().Set("Retry-After", "2")
		}
		w.WriteHeader(http.StatusServiceUnavailable)
		title := "Tailscale Login Required"
		heading := "Tailscale authentication required"
		bodyMsg := "The embedded Tailscale node on this PC is not signed in. Please sign in to Tailscale to connect."
		refreshTag := ""
		if errorCode == "not_ready" {
			title = "Connecting to Tailscale..."
			heading = "Connecting to Tailscale network..."
			bodyMsg = "The embedded Tailscale node is still starting. This page will retry automatically."
			refreshTag = `<meta http-equiv="refresh" content="2">`
		}
		fmt.Fprintf(w, `<!DOCTYPE html>
<html>
<head>
    <meta charset="utf-8">
    %s
    <title>%s</title>
    <style>
        body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; background: #111b21; color: #e9edef; display: flex; align-items: center; justify-content: center; height: 100vh; margin: 0; }
        .box { text-align: center; max-width: 460px; padding: 24px; background: #202c33; border-radius: 8px; border: 1px solid #2a3942; }
        h2 { font-size: 18px; margin-bottom: 8px; }
        p { font-size: 13px; color: #8696a0; line-height: 1.45; }
    </style>
</head>
<body data-hidachat-tsnet-error="%s">
    <div class="box">
        <h2>%s</h2>
        <p>%s</p>
    </div>
</body>
</html>`, refreshTag, title, template.HTMLEscapeString(errorCode), heading, bodyMsg)
		return
	}

	http.Error(w, "Service Unavailable ("+errorType+")", http.StatusServiceUnavailable)
}

// createProxyHandler builds the HTTP/WebSocket handler with local token auth, Origin verification,
// and fast-fail Tailscale state checks.
func createProxyHandler(proxy http.Handler, localToken string, proxyPort int, targetURL *url.URL, tsReady <-chan struct{}, statusFn func(context.Context) (string, string)) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// 1. Verify local auth token (mandatory for both HTTP and WebSocket, TODO #77)
		if !checkLocalAuth(r, localToken) {
			http.Error(w, "Forbidden: Invalid HidaChat Local Token", http.StatusForbidden)
			return
		}

		// 2. Verify original Origin before rewriting (prevents CSWSH and cross-origin bypass, TODO #77)
		origin := r.Header.Get("Origin")
		if origin != "" && !isAllowedOrigin(origin, proxyPort, targetURL) {
			http.Error(w, "Forbidden: Invalid Origin", http.StatusForbidden)
			return
		}

		// Always issue the HttpOnly cookie for subsequent requests
		if localToken != "" {
			http.SetCookie(w, &http.Cookie{
				Name:     "__htok",
				Value:    localToken,
				Path:     "/",
				SameSite: http.SameSiteLaxMode,
				HttpOnly: true,
			})
		}

		// 3. Fast-fail if embedded tsnet node requires login so requests never hang indefinitely
		if statusFn != nil {
			state, loginURL := statusFn(r.Context())
			if strings.EqualFold(state, "NeedsLogin") {
				writeTsnetUnavailableResponse(w, r, "needs_login", "TAILSCALE_NEEDS_LOGIN", loginURL)
				return
			}
			if !strings.EqualFold(state, "Running") {
				if tsReady != nil {
					select {
					case <-tsReady:
					case <-time.After(2 * time.Second):
					case <-r.Context().Done():
						return
					}
				}
				state, loginURL = statusFn(r.Context())
				if strings.EqualFold(state, "NeedsLogin") {
					writeTsnetUnavailableResponse(w, r, "needs_login", "TAILSCALE_NEEDS_LOGIN", loginURL)
					return
				}
				if !strings.EqualFold(state, "Running") {
					writeTsnetUnavailableResponse(w, r, "not_ready", "TAILSCALE_NOT_READY", loginURL)
					return
				}
			}
		} else if tsReady != nil {
			select {
			case <-tsReady:
			case <-time.After(2 * time.Second):
				log.Printf("[tsnetd][proxy] warning: tsReady timeout, proceeding anyway")
			case <-r.Context().Done():
				return
			}
		}

		proxy.ServeHTTP(w, r)
	})
}
