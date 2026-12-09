// Command tlsgateway terminates TLS for the isolated browser qualification.
package main

import (
	"encoding/pem"
	"fmt"
	"log"
	"net/http/httptest"
	"net/http/httputil"
	"net/url"
	"os"
	"os/signal"
	"syscall"
)

func main() {
	upstream, e := url.Parse(os.Args[1])
	if e != nil {
		log.Fatal(e)
	}
	server := httptest.NewTLSServer(httputil.NewSingleHostReverseProxy(upstream))
	defer server.Close()
	cert := pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: server.Certificate().Raw})
	if e = os.WriteFile(os.Args[2], cert, 0600); e != nil {
		log.Fatal(e)
	}
	fmt.Println(server.URL)
	done := make(chan os.Signal, 1)
	signal.Notify(done, os.Interrupt, syscall.SIGTERM)
	<-done
}
