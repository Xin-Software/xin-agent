// Package profile owns the web client's private XDG state.
package profile

import (
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"github.com/BurntSushi/toml"
	"io"
	"net"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
)

func ID() string { var b [24]byte; rand.Read(b[:]); return hex.EncodeToString(b[:]) }

type Connection struct {
	Name       string `toml:"name"`
	Endpoint   string `toml:"endpoint"`
	Credential string `toml:"credential"`
	Local      bool   `toml:"local,omitempty"`
	Last       string `toml:"last_connected,omitempty"`
}
type Config struct {
	Version     int    `toml:"schema_version"`
	Default     string `toml:"default_connection"`
	Application struct {
		Port int  `toml:"port"`
		Open bool `toml:"open_browser"`
	} `toml:"application"`
	Connections map[string]Connection `toml:"connections"`
}
type Store struct {
	Dir    string
	Config Config
	Tokens map[string]string
	lock   *os.File
}

func (s *Store) Close() { s.lock.Close() }
func directory(d string) error {
	real, e := filepath.EvalSymlinks(d)
	if e != nil {
		return e
	}
	i, e := os.Lstat(d)
	if e != nil {
		return e
	}
	if real != d || !i.IsDir() || i.Mode().Perm() != 0700 || int(i.Sys().(*syscall.Stat_t).Uid) != os.Getuid() {
		return errors.New("expected a private directory owned by this account (0700)")
	}
	return nil
}
func read(d, n string) ([]byte, error) {
	if e := directory(d); e != nil {
		return nil, e
	}
	f, e := os.OpenFile(filepath.Join(d, n), os.O_RDONLY|syscall.O_NOFOLLOW|syscall.O_NONBLOCK, 0)
	if e != nil {
		return nil, e
	}
	defer f.Close()
	i, e := f.Stat()
	if e != nil {
		return nil, e
	}
	st := i.Sys().(*syscall.Stat_t)
	if !i.Mode().IsRegular() || i.Mode().Perm() != 0600 || int(st.Uid) != os.Getuid() || st.Nlink != 1 || i.Size() > 1<<20 {
		return nil, errors.New("expected a private credential or configuration file (0600)")
	}
	return io.ReadAll(f)
}
func write(d, n string, b []byte) error {
	if _, e := read(d, n); e != nil && !os.IsNotExist(e) {
		return e
	}
	f, e := os.CreateTemp(d, ".pending-*")
	if e != nil {
		return e
	}
	defer os.Remove(f.Name())
	if _, e = f.Write(b); e == nil {
		e = f.Sync()
	}
	ce := f.Close()
	if e != nil {
		return e
	}
	if ce != nil {
		return ce
	}
	return os.Rename(f.Name(), filepath.Join(d, n))
}
func Open() (*Store, error) {
	base, e := os.UserConfigDir()
	if e != nil {
		return nil, e
	}
	d := filepath.Join(base, "xin-web")
	if e = os.MkdirAll(d, 0700); e != nil {
		return nil, e
	}
	if e = directory(d); e != nil {
		return nil, e
	}
	lock, e := os.Open(d)
	if e != nil {
		return nil, e
	}
	if syscall.Flock(int(lock.Fd()), syscall.LOCK_EX|syscall.LOCK_NB) != nil {
		lock.Close()
		return nil, errors.New("another web client is using this configuration")
	}
	s := &Store{Dir: d, lock: lock, Tokens: map[string]string{}}
	ok := false
	defer func() {
		if !ok {
			s.Close()
		}
	}()
	s.Config.Version = 1
	s.Config.Application.Port = 7332
	s.Config.Application.Open = true
	s.Config.Connections = map[string]Connection{}
	b, e := read(d, "config.toml")
	if e == nil {
		_, e = toml.Decode(string(b), &s.Config)
		if e != nil {
			return nil, errors.New("invalid config.toml")
		}
	} else if os.IsNotExist(e) {
		e = s.Save()
	}
	if e != nil {
		return nil, e
	}
	if s.Config.Version != 1 {
		return nil, errors.New("unsupported config.toml schema")
	}
	if port := s.Config.Application.Port; port < 0 || port > 65535 {
		return nil, errors.New("application.port must be between 0 and 65535")
	}
	for id, p := range s.Config.Connections {
		endpoint, e := Endpoint(p.Endpoint)
		if e != nil {
			return nil, e
		}
		if id == "" || strings.ContainsAny(id, "/\\?#") || p.Name == "" {
			return nil, errors.New("invalid saved connection identifier or name")
		}
		p.Endpoint = endpoint
		s.Config.Connections[id] = p
	}
	if s.Config.Default != "" {
		if _, ok := s.Config.Connections[s.Config.Default]; !ok {
			return nil, errors.New("default_connection must name a saved connection")
		}
	}
	b, e = read(d, "auth.json")
	if e == nil {
		if json.Unmarshal(b, &s.Tokens) != nil || s.Tokens == nil {
			return nil, errors.New("invalid auth.json")
		}
	} else if !os.IsNotExist(e) {
		return nil, e
	}
	ok = true
	return s, nil
}
func (s *Store) Save() error {
	var b bytes.Buffer
	if e := toml.NewEncoder(&b).Encode(s.Config); e != nil {
		return e
	}
	return write(s.Dir, "config.toml", b.Bytes())
}
func (s *Store) Secret(ref, value string) error {
	m := map[string]string{}
	for k, v := range s.Tokens {
		m[k] = v
	}
	if value == "" {
		delete(m, ref)
	} else {
		m[ref] = value
	}
	b, e := json.Marshal(m)
	if e != nil {
		return e
	}
	if e = write(s.Dir, "auth.json", b); e == nil {
		s.Tokens = m
	}
	return e
}
func Endpoint(input string) (string, error) {
	s := strings.TrimSpace(input)
	if !strings.Contains(s, "://") {
		s = "https://" + s
	}
	u, e := url.Parse(s)
	if e != nil || u.Hostname() == "" || u.User != nil || u.RawQuery != "" || u.Fragment != "" || strings.ContainsAny(s, "\\ \r\n\t") {
		return "", errors.New("enter a server address without a password, query or fragment")
	}
	if u.Port() != "" {
		n, e := strconv.Atoi(u.Port())
		if e != nil || n < 1 || n > 65535 {
			return "", errors.New("server port must be between 1 and 65535")
		}
	}
	local := net.ParseIP(u.Hostname()).IsLoopback() || u.Hostname() == "localhost"
	switch u.Scheme {
	case "https", "wss":
		u.Scheme = "wss"
	case "http", "ws":
		if !local {
			return "", errors.New("remote connections require HTTPS")
		}
		u.Scheme = "ws"
	default:
		return "", errors.New("expected an HTTPS server address")
	}
	if u.Path == "" || u.Path == "/" {
		u.Path = "/v1/ws"
	}
	return u.String(), nil
}
func localDir() string { d, _ := os.UserConfigDir(); return filepath.Join(d, "xin-agent") }
func LocalEndpoint() (string, error) {
	b, e := read(localDir(), "config.toml")
	if e != nil {
		return "", e
	}
	var c struct{ Server struct{ Port int } }
	if _, e = toml.Decode(string(b), &c); e != nil {
		return "", errors.New("invalid local server configuration")
	}
	if c.Server.Port == 0 {
		c.Server.Port = 7331
	}
	return Endpoint(fmt.Sprintf("http://127.0.0.1:%d", c.Server.Port))
}
func LocalToken(endpoint string, operator bool) (string, error) {
	u, e := LocalEndpoint()
	if e != nil || u != endpoint {
		return "", errors.New("local credentials require the discovered local endpoint")
	}
	if !operator {
		b, e := read(localDir(), "runner.token")
		return strings.TrimSpace(string(b)), e
	}
	b, e := read(localDir(), "auth.json")
	if e != nil {
		return "", e
	}
	var a struct{ Credentials map[string]string }
	if json.Unmarshal(b, &a) != nil {
		return "", errors.New("invalid local credentials")
	}
	return a.Credentials["server.operator"], nil
}
