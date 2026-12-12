package protocol

import (
	"context"
	"github.com/coder/websocket"
	"github.com/coder/websocket/wsjson"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

func TestNegotiationAndCorrelation(t *testing.T) {
	for _, tc := range []struct {
		version, id int
		ok          bool
	}{{1, 1, true}, {2, 1, false}, {1, 2, false}} {
		server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.Header.Get("Authorization") != "Bearer runner" {
				http.Error(w, "unauthorized", 401)
				return
			}
			ws, e := websocket.Accept(w, r, nil)
			if e != nil {
				return
			}
			defer ws.CloseNow()
			var request struct {
				ID     int
				Method string
			}
			if e = wsjson.Read(r.Context(), ws, &request); e != nil {
				return
			}
			if request.Method != "initialize" || request.ID != 1 {
				t.Error("missing initialization")
			}
			wsjson.Write(r.Context(), ws, map[string]any{"id": tc.id, "result": map[string]any{"protocolVersion": tc.version, "features": []string{"sessions", "execution-records"}}})
		}))
		c := Client{Endpoint: "ws" + strings.TrimPrefix(server.URL, "http"), Token: "runner"}
		s, e := c.Connect(context.Background())
		if (e == nil) != tc.ok {
			t.Errorf("negotiation: %v", e)
		}
		if s != nil {
			s.Close()
		}
		server.Close()
	}
}
func TestRedirectDoesNotForwardCredentials(t *testing.T) {
	called := false
	other := httptest.NewServer(http.HandlerFunc(func(http.ResponseWriter, *http.Request) { called = true }))
	defer other.Close()
	first := httptest.NewServer(http.RedirectHandler(other.URL, 302))
	defer first.Close()
	c := Client{"ws" + strings.TrimPrefix(first.URL, "http"), "runner"}
	if _, e := c.Connect(context.Background()); e == nil || called {
		t.Fatal("followed redirected endpoint")
	}
}

func TestReconnectReceivesCurrentRecordsWithoutReplay(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer runner" {
			t.Error("wrong credential")
			return
		}
		if r.URL.Path != "/v1/executions/run/changes" || r.URL.RawQuery != "" {
			t.Error("unexpected replay request", r.URL)
			return
		}
		w.Header().Set("Content-Type", "text/event-stream")
		w.Write([]byte("data: {\"executionId\":\"run\",\"revision\":9,\"status\":\"completed\"}\n\n"))
	}))
	defer server.Close()
	c := Client{"ws" + strings.TrimPrefix(server.URL, "http") + "/v1/ws", "runner"}
	for i := 0; i < 2; i++ {
		var seen []Event
		if e := c.Follow(context.Background(), "run", func(ev Event) error { seen = append(seen, ev); return nil }); e != nil {
			t.Fatal(e)
		}
		if len(seen) != 1 || seen[0].Revision != 9 || !seen[0].Terminal() {
			t.Fatal(seen)
		}
	}
}
