package protocol

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"github.com/coder/websocket/wsjson"
	"net/http"
	"slices"
	"strings"
)

type Event struct {
	RunID    string
	Sequence int64
	Type     string
	Text     string
}

func (e Event) Terminal() bool {
	switch e.Type {
	case "execution.completed", "execution.failed", "execution.cancelled", "execution.interrupted", "execution.uncertain":
		return true
	}
	return false
}

var errGap = errors.New("execution replay gap")

// Follow reads one bounded stream until a terminal event, interruption or
// cancellation. A gap advances only after scanning the authoritative trace.
// The caller resumes with the sequence last acknowledged by its consumer.
func (c Client) Follow(ctx context.Context, id string, cursor int64, emit func(Event) error) error {
	terminal := false
	receive := func(ev Event) error {
		if ev.RunID == id && (ev.Type == "assistant.preview" || ev.Type == "process.preview") && ev.Sequence == 0 && len(ev.Text) <= 32768 {
			return emit(ev)
		}
		if ev.RunID != id || ev.Sequence <= cursor {
			return nil
		}
		if e := emit(ev); e != nil {
			return e
		}
		cursor = ev.Sequence
		terminal = ev.Terminal()
		return nil
	}
	for ctx.Err() == nil {
		var e error
		if strings.HasSuffix(c.Endpoint, "/v1/ws") {
			e = c.readStream(ctx, id, cursor, receive)
		} else {
			e = c.readSubscription(ctx, id, cursor, receive)
		}
		if !errors.Is(e, errGap) {
			if terminal {
				return nil
			}
			if e == nil {
				return emit(Event{RunID: id, Sequence: cursor, Type: "snapshot"})
			}
			return e
		}
		last, e := c.CatchUp(ctx, id, cursor)
		if e != nil {
			return e
		}
		if last <= cursor {
			return errors.New("server returned a non-advancing replay cursor")
		}
		cursor = last
		if e = emit(Event{RunID: id, Sequence: cursor, Type: "snapshot"}); e != nil {
			return e
		}
	}
	return ctx.Err()
}
func (c Client) readStream(ctx context.Context, id string, cursor int64, receive func(Event) error) error {
	res, e := c.Stream(ctx, id, cursor)
	if e != nil {
		return e
	}
	defer res.Body.Close()
	if res.StatusCode == http.StatusConflict {
		return errGap
	}
	if res.StatusCode != 200 {
		return errors.New("server stream unavailable")
	}
	scan := bufio.NewScanner(res.Body)
	scan.Buffer(make([]byte, 4096), 256<<10)
	for scan.Scan() {
		line := scan.Text()
		if line == "event: gap" {
			return errGap
		}
		data, ok := strings.CutPrefix(line, "data: ")
		if !ok {
			continue
		}
		var ev Event
		if e = json.Unmarshal([]byte(data), &ev); e != nil {
			return errors.New("invalid journal event")
		}
		if e = receive(ev); e != nil {
			return e
		}
		if ev.Terminal() {
			return nil
		}
	}
	return scan.Err()
}
func (c Client) readSubscription(ctx context.Context, id string, cursor int64, receive func(Event) error) error {
	handshake, done := Deadline(ctx)
	s, e := c.Connect(handshake)
	if e != nil {
		done()
		return e
	}
	defer s.Close()
	params := map[string]any{"runId": id, "afterSequence": cursor}
	if slices.Contains(s.Caps.Features, "assistant-previews") {
		params["previews"] = true
	}
	e = s.Call(handshake, "execution/subscribe", params, nil)
	done()
	if e != nil {
		var rpc *RPCError
		if errors.As(e, &rpc) && rpc.Code == -32009 {
			return errGap
		}
		return e
	}
	for {
		var n struct {
			Method string
			Params Event
		}
		if e = wsjson.Read(ctx, s.ws, &n); e != nil {
			return e
		}
		if n.Params.RunID != id {
			continue
		}
		if n.Method == "execution/gap" {
			return errGap
		}
		if n.Method != "execution/event" && n.Method != "execution/preview" {
			continue
		}
		if e = receive(n.Params); e != nil {
			return e
		}
		if n.Params.Terminal() {
			return nil
		}
	}
}
