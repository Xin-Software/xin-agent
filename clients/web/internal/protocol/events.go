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
	ExecutionID string
	Revision    int64
	Status      string
	Kind        string
	Text        string
}

func (e Event) Terminal() bool {
	return slices.Contains([]string{"completed", "failed", "cancelled", "interrupted", "uncertain"}, e.Status)
}

// Each connection receives a current-record invalidation, even without new writes.
// No durable replay or transient delivery guarantee is implied by Revision.
func (c Client) Follow(ctx context.Context, id string, emit func(Event) error) error {
	receive := func(ev Event) error {
		if ev.ExecutionID != id {
			return nil
		}
		if len(ev.Text) > 32768 {
			return errors.New("preview too large")
		}
		return emit(ev)
	}
	if strings.HasSuffix(c.Endpoint, "/v1/ws") {
		return c.readStream(ctx, id, receive)
	}
	return c.readSubscription(ctx, id, receive)
}
func (c Client) readStream(ctx context.Context, id string, receive func(Event) error) error {
	res, e := c.Stream(ctx, id)
	if e != nil {
		return e
	}
	defer res.Body.Close()
	if res.StatusCode != http.StatusOK {
		return errors.New("execution changes unavailable")
	}
	scan := bufio.NewScanner(res.Body)
	scan.Buffer(make([]byte, 4096), 256<<10)
	for scan.Scan() {
		data, ok := strings.CutPrefix(scan.Text(), "data: ")
		if !ok {
			continue
		}
		var ev Event
		if e = json.Unmarshal([]byte(data), &ev); e != nil {
			return errors.New("invalid execution change")
		}
		if e = receive(ev); e != nil {
			return e
		}
	}
	return scan.Err()
}
func (c Client) readSubscription(ctx context.Context, id string, receive func(Event) error) error {
	handshake, done := Deadline(ctx)
	s, e := c.Connect(handshake)
	if e != nil {
		done()
		return e
	}
	defer s.Close()
	params := map[string]any{"executionId": id}
	if slices.Contains(s.Caps.Features, "assistant-previews") {
		params["previews"] = true
	}
	e = s.Call(handshake, "execution/subscribe", params, nil)
	done()
	if e != nil {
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
		if n.Method != "execution/changed" && n.Method != "execution/preview" {
			continue
		}
		if e = receive(n.Params); e != nil {
			return e
		}
	}
}
