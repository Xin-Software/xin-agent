// xin-web is an independent loopback presentation client for Xin protocol 1.
package main

import (
	"bytes"
	"context"
	"embed"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"html/template"
	"io/fs"
	"log"
	"net"
	"net/http"
	"os"
	"os/exec"
	"os/signal"
	"path/filepath"
	"regexp"

	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/Xin-Software/xin-agent/clients/web/internal/profile"
	"github.com/yuin/goldmark"
)

//go:embed templates/*.html static
var assets embed.FS
var version = "dev"

const product = "Xin Web"

var identifier = regexp.MustCompile(`^[a-zA-Z0-9_-]{1,128}$`)
var templates = template.Must(template.New("").Funcs(template.FuncMap{"isString": func(v any) bool { _, ok := v.(string); return ok }, "pretty": func(v any) string { b, _ := json.MarshalIndent(v, "", "  "); return string(b) }, "markdown": func(s string) template.HTML {
	var b bytes.Buffer
	goldmark.Convert([]byte(s), &b)
	return template.HTML(b.String())
}, "last": func(a []M) int { return len(a) - 1 }, "key": profile.ID}).ParseFS(assets, "templates/*.html"))

type app struct {
	ticketUsed                           atomic.Bool
	mu                                   sync.Mutex
	store                                *profile.Store
	host, ticket, cookie, csrf, operator string
	scope                                context.Context
	cancel                               context.CancelFunc
}

func main() {
	if len(os.Args) > 1 {
		switch os.Args[1] {
		case "version":
			fmt.Println(version)
			return
		case "update", "uninstall":
			path, _ := os.Executable()
			script := filepath.Join(filepath.Dir(path), "install-web.sh")
			args := []string{script}
			if os.Args[1] == "uninstall" {
				args = append(args, "--uninstall")
			}
			args = append(args, os.Args[2:]...)
			c := exec.Command("bash", args...)
			c.Stdout = os.Stdout
			c.Stderr = os.Stderr
			c.Stdin = os.Stdin
			if c.Run() != nil {
				log.Fatal("installation command failed; check the installer output")
			}
			return
		}
	}
	port := flag.Int("port", -1, "loopback listening port")
	noBrowser := flag.Bool("no-browser", false, "print the private launch link without opening it")
	flag.Usage = func() {
		fmt.Fprintln(flag.CommandLine.Output(), "Usage: xin-web [--no-browser] [--port PORT] | version | update [--check] | uninstall [--purge]")
		flag.PrintDefaults()
	}
	flag.Parse()
	if flag.NArg() != 0 {
		flag.Usage()
		os.Exit(2)
	}
	st, e := profile.Open()
	if e != nil {
		log.Fatal(e)
	}
	defer st.Close()
	if *port == -1 {
		*port = st.Config.Application.Port
	}
	l, e := net.Listen("tcp4", fmt.Sprintf("127.0.0.1:%d", *port))
	if e != nil {
		log.Fatal("cannot listen on the selected port; choose another with --port")
	}
	a := &app{store: st, host: l.Addr().String(), ticket: profile.ID(), cookie: profile.ID(), csrf: profile.ID()}
	a.scope, a.cancel = context.WithCancel(context.Background())
	srv := &http.Server{Handler: a.handler(), ReadHeaderTimeout: 5 * time.Second, ReadTimeout: 20 * time.Second, IdleTimeout: 60 * time.Second, MaxHeaderBytes: 32768}
	entry := "http://" + a.host + "/open/" + a.ticket
	fmt.Printf("%s %s\nOpen this private link on this workstation:\n%s\nPress Ctrl+C to stop.\n", product, version, entry)
	if !*noBrowser && st.Config.Application.Open {
		if c := exec.Command("xdg-open", entry); c.Start() == nil {
			go c.Wait()
		}
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	go func() { <-ctx.Done(); a.cancelScope(); srv.Close() }()
	if e = srv.Serve(l); !errors.Is(e, http.ErrServerClosed) {
		log.Fatal(e)
	}
}
func (a *app) cancelScope() { a.mu.Lock(); defer a.mu.Unlock(); a.cancel() }
func (a *app) reset() {
	a.cancel()
	a.scope, a.cancel = context.WithCancel(context.Background())
	a.operator = ""
}

type resourceTab struct{ Kind, Label string }

type page struct {
	ResourceType                                                                                    string
	ResourceTabs                                                                                    []resourceTab
	PendingCount, NextOffset                                                                        int
	Area, Heading, ID, Name, Base, CSRF, Error, Notice, Local, Role                                 string
	Connected, Operator, Author, Archived                                                           bool
	Profiles                                                                                        map[string]profile.Connection
	Items, Workflows, Workspaces, Artifacts, Pending, Turns, Visits, Children, ValueEvidence, Tools []M
	Detail, Session, Usage, Artifact, TestTool, ToolEvidence                                        M
	ModelCalls                                                                                      []M
	ModelEvidence                                                                                   []M

	ContextStructure                                                                         M
	Attempt                                                                                  string
	PromptSupport, Editor, ToolRegistration, ValueSchemas                                    bool
	Stream, Run, Filter, RecordCursor, ModelCursor, ToolCursor, ExecutionCursor, ChildCursor string
}
type M = map[string]any

func text(m M, k string) string { s, _ := m[k].(string); return s }
func (a *app) page(area string) page {
	a.mu.Lock()
	defer a.mu.Unlock()
	id := a.store.Config.Default
	p := page{Area: area, ID: id, Name: a.store.Config.Connections[id].Name, CSRF: a.csrf, Role: "runner", Profiles: map[string]profile.Connection{}}
	for k, v := range a.store.Config.Connections {
		p.Profiles[k] = v
	}
	p.Base = "/s/" + id + "/runner"
	p.Operator = a.operator != ""
	if area == "Connections" {
		p.Local, _ = profile.LocalEndpoint()
	}
	return p
}
func render(w http.ResponseWriter, r *http.Request, p page) {
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	t := "layout"
	if r.Header.Get("HX-Target") == "workspace" {
		t = "workspace"
	}
	if e := templates.ExecuteTemplate(w, t, p); e != nil {
		log.Print("page rendering failed: ", e)
	}
}
func (a *app) handler() http.Handler {
	mux := http.NewServeMux()
	statics, _ := fs.Sub(assets, "static")
	mux.Handle("GET /static/", http.StripPrefix("/static/", http.FileServerFS(statics)))
	mux.HandleFunc("GET /{$}", func(w http.ResponseWriter, r *http.Request) {
		p := a.page("")
		dest := "/connections"
		if p.Name != "" {
			dest = p.Base + "/workflows"
		}
		http.Redirect(w, r, dest, 303)
	})
	mux.HandleFunc("GET /connections", func(w http.ResponseWriter, r *http.Request) { render(w, r, a.page("Connections")) })
	mux.HandleFunc("POST /connections/{action}", a.connection)
	mux.HandleFunc("GET /s/{server}/{role}/{area}", a.workspace)
	mux.HandleFunc("POST /s/{server}/{role}/action/{action}", a.action)
	mux.HandleFunc("POST /s/{server}/{role}/editor/{action}", a.editorRPC)
	mux.HandleFunc("GET /s/{server}/{role}/events/{run}", a.events)
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Cache-Control", "no-store")
		w.Header().Set("Referrer-Policy", "same-origin")
		w.Header().Set("X-Content-Type-Options", "nosniff")
		w.Header().Set("Content-Security-Policy", "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; font-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'")
		origin := r.Header.Get("Origin")
		if r.Host != a.host || (origin != "" && origin != "http://"+a.host) || r.Header.Get("Sec-Fetch-Site") == "cross-site" {
			http.Error(w, "Local access only", 403)
			return
		}
		if r.Method == "GET" && r.URL.Path == "/open/"+a.ticket && a.ticketUsed.CompareAndSwap(false, true) {
			w.Header().Set("Referrer-Policy", "no-referrer")
			http.SetCookie(w, &http.Cookie{Name: "xin_web", Value: a.cookie, Path: "/", HttpOnly: true, SameSite: http.SameSiteStrictMode})
			http.Redirect(w, r, "/", 303)
			return
		}
		c, e := r.Cookie("xin_web")
		if e != nil || c.Value != a.cookie {
			http.Error(w, "Open the private link printed by xin-web.", 403)
			return
		}
		if r.Method != "GET" && r.Method != "HEAD" {
			r.Body = http.MaxBytesReader(w, r.Body, 128<<10)
			if r.Header.Get("X-CSRF-Token") != a.csrf && r.PostFormValue("csrf") != a.csrf {
				http.Error(w, "Reload this page to renew its form.", 403)
				return
			}
		}
		mux.ServeHTTP(w, r)
	})
}
