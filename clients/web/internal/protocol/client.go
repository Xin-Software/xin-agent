// Package protocol consumes the Xin Agent v1 public API. A request owns its
// socket so cancellation and concurrent browser tabs cannot exchange replies.
package protocol

import (
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"net"

	"net/http"
	"slices"
	"strings"
	"time"

	"github.com/coder/websocket"
	"github.com/coder/websocket/wsjson"
)

var transport = func() *http.Transport {
	t := http.DefaultTransport.(*http.Transport).Clone()
	t.ResponseHeaderTimeout = 12 * time.Second
	return t
}()
var HTTP = &http.Client{Transport: transport, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}

type RPCError struct {
	Code    int
	Message string
}

func (e *RPCError) Error() string {
	return fmt.Sprintf("%s (%d)", strings.ReplaceAll(e.Message, "_", " "), e.Code)
}

type Client struct{ Endpoint, Token string }
type Capabilities struct {
	ProtocolVersion int
	Features        []string
}
type Socket struct {
	ws   *websocket.Conn
	next int
	Caps Capabilities
}

func (s *Socket) Close() { s.ws.CloseNow() }
func (c Client) Connect(ctx context.Context) (*Socket, error) {
	if c.Token == "" {
		return nil, errors.New("authentication required")
	}
	ws, r, e := websocket.Dial(ctx, c.Endpoint, &websocket.DialOptions{HTTPClient: HTTP, HTTPHeader: http.Header{"Authorization": []string{"Bearer " + c.Token}}})
	if e != nil {
		if r != nil && (r.StatusCode == 401 || r.StatusCode == 403) {
			return nil, errors.New("authentication rejected — check this server’s credential")
		}
		var cert *tls.CertificateVerificationError
		var dns *net.DNSError
		switch {
		case errors.As(e, &cert):
			return nil, errors.New("TLS verification failed — check the hostname, certificate chain and trusted CA")
		case errors.As(e, &dns):
			return nil, errors.New("server name could not be resolved — check the address and DNS")
		default:
			return nil, errors.New("server unreachable — check the address, network and service status")
		}
	}
	ws.SetReadLimit(4 << 20)
	s := &Socket{ws: ws}
	if e = s.Call(ctx, "initialize", map[string]int{"protocolVersion": 1}, &s.Caps); e != nil || s.Caps.ProtocolVersion != 1 {
		s.Close()
		return nil, errors.New("incompatible server — Xin protocol 1 is required")
	}
	for _, feature := range []string{"sessions", "execution-replay", "trace"} {
		if !slices.Contains(s.Caps.Features, feature) {
			s.Close()
			return nil, fmt.Errorf("incompatible server: missing %s capability", feature)
		}
	}
	return s, nil
}
func (s *Socket) Call(ctx context.Context, method string, p, out any) error {
	s.next++
	if p == nil {
		p = struct{}{}
	}
	if e := wsjson.Write(ctx, s.ws, map[string]any{"jsonrpc": "2.0", "id": s.next, "method": method, "params": p}); e != nil {
		return errors.New("connection interrupted; inspect the server before retrying")
	}
	var reply struct {
		ID     int
		Result json.RawMessage
		Error  *RPCError
	}
	if e := wsjson.Read(ctx, s.ws, &reply); e != nil || reply.ID != s.next {
		return errors.New("response unavailable; inspect the server before retrying")
	}
	if reply.Error != nil {
		return reply.Error
	}
	if out == nil {
		return nil
	}
	return json.Unmarshal(reply.Result, out)
}
func (c Client) Stream(ctx context.Context, id string, cursor int64) (*http.Response, error) {
	base := strings.TrimSuffix(c.Endpoint, "/v1/ws")
	if base == c.Endpoint {
		return nil, errors.New("live REST stream requires the standard WebSocket path")
	}
	addr := "http" + strings.TrimPrefix(base, "ws") + fmt.Sprintf("/v1/runs/%s/stream?afterSequence=%d", id, cursor)
	req, e := http.NewRequestWithContext(ctx, "GET", addr, nil)
	if e != nil {
		return nil, e
	}
	req.Header.Set("Authorization", "Bearer "+c.Token)
	return HTTP.Do(req)
}
func Deadline(ctx context.Context) (context.Context, context.CancelFunc) {
	return context.WithTimeout(ctx, 12*time.Second)
}
func (c Client) CatchUp(parent context.Context, id string, cursor int64) (int64, error) {
	ctx, cancel := Deadline(parent)
	defer cancel()
	s, e := c.Connect(ctx)
	if e != nil {
		return cursor, e
	}
	defer s.Close()
	for {
		var rows []struct{ Sequence int64 }
		if e = s.Call(ctx, "execution/trace", map[string]any{"runId": id, "afterSequence": cursor}, &rows); e != nil {
			return cursor, e
		}
		if len(rows) == 0 {
			return cursor, nil
		}
		last := rows[len(rows)-1].Sequence
		if last <= cursor {
			return cursor, errors.New("invalid trace cursor")
		}
		cursor = last
	}
}
