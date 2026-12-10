package main

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"slices"
	"strconv"
	"strings"
	"time"

	"github.com/Xin-Software/xin-agent/clients/web/internal/protocol"
)

func (a *app) editorRPC(w http.ResponseWriter, r *http.Request) {
	s, ctx, done, e := a.socket(r)
	if e != nil {
		http.Error(w, e.Error(), 409)
		return
	}
	defer done()
	op := r.PathValue("action")
	m := "workflow/manage/" + op
	switch op {
	case "trace":
		m = "execution/trace"
	case "topology":
		m = "execution/topology"
		if !slices.Contains(s.Caps.Features, "execution-topology") {
			http.Error(w, "This server provides the journal and visits but does not advertise pinned topology.", 409)
			return
		}
	case "models":
		m = "models/list"
	case "type-dependencies", "type-list", "type-validate", "type-register", "type-retire":
		m = strings.Replace(op, "-", "/", 1)
	case "bindings", "contracts", "get", "list", "save", "check", "try", "publish", "revision":
		if r.PathValue("role") != "operator" || !slices.Contains(s.Caps.Features, "workflow-authoring") {
			http.Error(w, "Workflow authoring requires operator access and a compatible server.", 403)
			return
		}
	default:
		http.NotFound(w, r)
		return
	}
	var p json.RawMessage
	if e = json.NewDecoder(r.Body).Decode(&p); e != nil {
		http.Error(w, "Invalid request", 400)
		return
	}
	var out json.RawMessage
	if e = s.Call(ctx, m, p, &out); e != nil {
		http.Error(w, e.Error(), 409)
		return
	}
	w.Header().Set("Content-Type", "application/json")
	w.Write(out)
}

var streams = make(chan struct{}, 16)

func (a *app) events(w http.ResponseWriter, r *http.Request) {
	id := r.PathValue("run")
	if !identifier.MatchString(id) {
		http.Error(w, "Invalid execution", 400)
		return
	}
	c, scope, e := a.client(r)
	if e != nil {
		http.Error(w, e.Error(), 409)
		return
	}
	ctx, cancel := context.WithCancel(r.Context())
	stop := context.AfterFunc(scope, cancel)
	defer stop()
	defer cancel()
	select {
	case streams <- struct{}{}:
		defer func() { <-streams }()
	default:
		http.Error(w, "Close an unused execution tab", 429)
		return
	}
	cursor, _ := strconv.ParseInt(r.Header.Get("Last-Event-ID"), 10, 64)
	cursor = max(0, cursor)
	w.Header().Set("Content-Type", "text/event-stream")
	ctl := http.NewResponseController(w)
	send := func(event string, seq int64) error {
		ctl.SetWriteDeadline(time.Now().Add(5 * time.Second))
		if _, e := fmt.Fprintf(w, "id: %d\nevent: %s\ndata: {}\n\n", seq, event); e != nil {
			return e
		}
		return ctl.Flush()
	}
	// EventSource reconnects using the last delivered cursor. Only invalidations
	// and explicitly public response previews cross this boundary.
	err := c.Follow(ctx, id, cursor, func(event protocol.Event) error {
		if event.Type == "assistant.preview" || event.Type == "process.preview" {
			data, err := json.Marshal(map[string]string{"text": event.Text, "kind": event.Type})
			if err != nil {
				return err
			}
			ctl.SetWriteDeadline(time.Now().Add(5 * time.Second))
			if _, err = fmt.Fprintf(w, "event: preview\ndata: %s\n\n", data); err != nil {
				return err
			}
			return ctl.Flush()
		}
		cursor = event.Sequence
		if event.Terminal() {
			return send("terminal", cursor)
		}
		return send("snapshot", cursor)
	})
	if err != nil && ctx.Err() == nil {
		send("reconnect", cursor)
	}
}
