package main

import (
	"context"
	"errors"
	"maps"
	"net/http"
	"strings"
	"time"

	"github.com/Xin-Software/xin-agent/clients/web/internal/profile"
	"github.com/Xin-Software/xin-agent/clients/web/internal/protocol"
)

func (a *app) connection(w http.ResponseWriter, r *http.Request) {
	p := a.page("Connections")
	err := func(e error) { p.Error = e.Error(); render(w, r, p) }
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.store
	previous := s.Config
	previous.Connections = maps.Clone(s.Config.Connections)
	committed := false
	defer func() {
		if !committed {
			s.Config = previous
		}
	}()
	retired := ""
	id := r.PostFormValue("id")
	old, exists := s.Config.Connections[id]
	action := r.PathValue("action")
	switch action {
	case "save":
		name := strings.TrimSpace(r.PostFormValue("name"))
		if name == "" || len(name) > 96 {
			err(errors.New("enter a name of up to 96 characters"))
			return
		}
		local := r.PostFormValue("local") == "on"
		endpoint, e := profile.Endpoint(r.PostFormValue("endpoint"))
		if local {
			endpoint, e = profile.LocalEndpoint()
		}
		if e != nil {
			err(e)
			return
		}
		token := r.PostFormValue("token")
		if id != "" && !exists {
			http.Error(w, "Unknown connection", 404)
			return
		}
		if !exists || old.Endpoint != endpoint || old.Local != local {
			if !local && token == "" {
				err(errors.New("enter the runner token for this endpoint"))
				return
			}
			if exists {
				retired = old.Credential
				delete(s.Config.Connections, id)
			}
			id = profile.ID()
			old = profile.Connection{Credential: id}
		}
		if token != "" && !local {
			if exists && old.Credential != "" && s.Tokens[old.Credential] != "" {
				retired = old.Credential
				old.Credential = profile.ID()
			}
			if e = s.Secret(old.Credential, token); e != nil {
				err(e)
				return
			}
		}
		old.Name = name
		old.Endpoint = endpoint
		old.Local = local
		s.Config.Connections[id] = old
		s.Config.Default = id
		a.reset()
	case "select", "remove", "test", "unlock", "lock":
		if !exists {
			http.Error(w, "Unknown connection", 404)
			return
		}
		switch action {
		case "select":
			s.Config.Default = id
			a.reset()
		case "remove":
			delete(s.Config.Connections, id)
			if s.Config.Default == id {
				s.Config.Default = ""
				a.reset()
			}
			retired = old.Credential
		case "lock":
			a.reset()
		case "test", "unlock":
			op := action == "unlock"
			if op && s.Config.Default != id {
				http.Error(w, "Select this server first", 409)
				return
			}
			tok := s.Tokens[old.Credential]
			if op {
				tok = r.PostFormValue("operator")
			}
			if old.Local {
				var e error
				tok, e = profile.LocalToken(old.Endpoint, op)
				if e != nil {
					err(e)
					return
				}
			}
			ctx, cancel := protocol.Deadline(r.Context())
			defer cancel()
			sock, e := (protocol.Client{Endpoint: old.Endpoint, Token: tok}).Connect(ctx)
			if e != nil {
				err(e)
				return
			}
			defer sock.Close()
			if op {
				if e = sock.Call(ctx, "workflow/manage/list", nil, nil); e != nil {
					err(e)
					return
				}
				a.operator = tok
			}
			old.Last = time.Now().UTC().Format(time.RFC3339)
			s.Config.Connections[id] = old
		}
	default:
		http.NotFound(w, r)
		return
	}
	if e := s.Save(); e != nil {
		err(e)
		return
	}
	committed = true
	if retired != "" {
		inUse := false
		for _, p := range s.Config.Connections {
			if p.Credential == retired {
				inUse = true
			}
		}
		if !inUse {
			if e := s.Secret(retired, ""); e != nil {
				err(e)
				return
			}
		}
	}
	dest := "/connections"
	if action == "select" || action == "save" {
		dest = "/s/" + id + "/runner/workflows"
	}
	if action == "unlock" {
		dest = "/s/" + id + "/operator/workflows"
	}
	http.Redirect(w, r, dest, 303)
}
func (a *app) client(r *http.Request) (protocol.Client, context.Context, error) {
	a.mu.Lock()
	defer a.mu.Unlock()
	id := r.PathValue("server")
	p, ok := a.store.Config.Connections[id]
	if !ok || a.store.Config.Default != id {
		return protocol.Client{}, nil, errors.New("server selection changed; reopen the workspace")
	}
	var t string
	switch r.PathValue("role") {
	case "operator":
		t = a.operator
		if t == "" {
			return protocol.Client{}, nil, errors.New("unlock operator access in Connections")
		}
	case "runner":
		t = a.store.Tokens[p.Credential]
		if p.Local {
			var e error
			t, e = profile.LocalToken(p.Endpoint, false)
			if e != nil {
				return protocol.Client{}, nil, e
			}
		}
	default:
		return protocol.Client{}, nil, errors.New("unknown authority")
	}
	return protocol.Client{Endpoint: p.Endpoint, Token: t}, a.scope, nil
}
func (a *app) socket(r *http.Request) (*protocol.Socket, context.Context, func(), error) {
	c, scope, e := a.client(r)
	if e != nil {
		return nil, nil, func() {}, e
	}
	ctx, cancel := protocol.Deadline(r.Context())
	stop := context.AfterFunc(scope, cancel)
	done := func() { stop(); cancel() }
	s, e := c.Connect(ctx)
	if e != nil {
		done()
		return nil, nil, func() {}, e
	}
	return s, ctx, func() { s.Close(); done() }, nil
}
