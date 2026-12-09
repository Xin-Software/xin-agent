package main

import (
	"context"
	"github.com/Xin-Software/xin-agent/clients/web/internal/profile"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"testing"
)

func TestBrowserBoundary(t *testing.T) {
	t.Setenv("XDG_CONFIG_HOME", t.TempDir())
	s, e := profile.Open()
	if e != nil {
		t.Fatal(e)
	}
	defer s.Close()
	a := app{store: s, host: "127.0.0.1:7332", cookie: "session", csrf: "csrf", ticket: "ticket"}
	a.scope, a.cancel = context.WithCancel(context.Background())
	defer a.cancelScope()
	h := a.handler()
	for _, v := range []struct {
		method, path, host, origin, token string
		cookie                            bool
		status                            int
	}{{"GET", "/connections", a.host, "", "", false, 403}, {"GET", "/connections", "rebind.example", "", "", true, 403}, {"POST", "/connections/save", a.host, "https://remote.test", "csrf", true, 403}, {"POST", "/connections/save", a.host, "", "", true, 403}, {"GET", "/connections", a.host, "", "", true, 200}, {"GET", "/open/ticket", a.host, "", "", false, 303}} {
		r := httptest.NewRequest(v.method, "http://"+a.host+v.path, strings.NewReader(url.Values{"csrf": {v.token}}.Encode()))
		r.Host = v.host
		r.Header.Set("Origin", v.origin)
		r.Header.Set("Content-Type", "application/x-www-form-urlencoded")
		if v.cookie {
			r.AddCookie(&http.Cookie{Name: "xin_web", Value: a.cookie})
		}
		w := httptest.NewRecorder()
		h.ServeHTTP(w, r)
		if w.Code != v.status {
			t.Errorf("%s %s: %d", v.method, v.path, w.Code)
		}
		if w.Header().Get("Cache-Control") != "no-store" {
			t.Fatal("sensitive caching")
		}
	}
	s.Config.Default = "first"
	s.Config.Connections["first"] = profile.Connection{Endpoint: "wss://example.org/v1/ws", Credential: "first"}
	s.Tokens["first"] = "runner"
	r := httptest.NewRequest("GET", "/", nil)
	r.SetPathValue("server", "second")
	r.SetPathValue("role", "runner")
	if _, _, e := a.client(r); e == nil {
		t.Fatal("foreign server scope")
	}
	r.SetPathValue("server", "first")
	r.SetPathValue("role", "operator")
	if _, _, e := a.client(r); e == nil {
		t.Fatal("implicit operator authority")
	}
}
func TestUntrustedOutput(t *testing.T) {
	p := page{Area: "Conversations", Connected: true, Session: M{"workflow": "example", "sessionId": "s"}, Turns: []M{{"result": "<script>alert(1)</script>\n\n[unsafe](javascript:alert(2))", "prompt": "<img src=x onerror=alert(1)>", "runId": "r", "state": "completed"}}}
	w := httptest.NewRecorder()
	render(w, httptest.NewRequest("GET", "/", nil), p)
	for _, bad := range []string{"<script>alert", "href=\"javascript:", "<img src=x"} {
		if strings.Contains(w.Body.String(), bad) {
			t.Fatalf("unsafe markup %q", bad)
		}
	}
}
