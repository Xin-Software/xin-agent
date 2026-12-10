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
			wsjson.Write(r.Context(), ws, map[string]any{"id": tc.id, "result": map[string]any{"protocolVersion": tc.version, "features": []string{"sessions", "execution-replay", "trace"}}})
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

func TestDurableStreamGapAndResume(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer runner" {
			t.Error("wrong stream credential")
			return
		}
		if r.URL.Path == "/v1/ws" {
			ws, e := websocket.Accept(w, r, nil)
			if e != nil {
				return
			}
			defer ws.CloseNow()
			for {
				var msg struct {
					ID     int
					Method string
					Params struct{ AfterSequence int }
				}
				if wsjson.Read(r.Context(), ws, &msg) != nil {
					return
				}
				var result any
				switch msg.Method {
				case "initialize":
					result = Capabilities{1, []string{"sessions", "trace", "execution-replay"}}
				case "execution/trace":
					if msg.Params.AfterSequence == 0 {
						result = []Event{{RunID: "run", Sequence: 4}}
					} else {
						result = []Event{}
					}
				default:
					t.Error("unexpected call", msg.Method)
					return
				}
				wsjson.Write(r.Context(), ws, map[string]any{"id": msg.ID, "result": result})
			}
		}
		if r.URL.Path != "/v1/runs/run/stream" {
			t.Error(r.URL.Path)
			return
		}
		if r.URL.Query().Get("afterSequence") == "0" {
			http.Error(w, "gap", 409)
			return
		}
		if r.URL.Query().Get("afterSequence") != "4" {
			t.Error("wrong replay cursor")
		}
		w.Header().Set("Content-Type", "text/event-stream")
		w.Write([]byte("event: preview\ndata: {\"runId\":\"run\",\"type\":\"assistant.preview\",\"text\":\"Hello\"}\n\n"))
		w.Write([]byte("id: 5\ndata: {\"runId\":\"run\",\"sequence\":5,\"type\":\"execution.completed\"}\n\n"))
	}))
	defer server.Close()
	c := Client{"ws" + strings.TrimPrefix(server.URL, "http") + "/v1/ws", "runner"}
	var seen []Event
	if e := c.Follow(context.Background(), "run", 0, func(ev Event) error { seen = append(seen, ev); return nil }); e != nil {
		t.Fatal(e)
	}
	if len(seen) != 3 || seen[0].Sequence != 4 || seen[1].Text != "Hello" || !seen[2].Terminal() || seen[2].Sequence != 5 {
		t.Fatal(seen)
	}
}
