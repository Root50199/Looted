package main

import (
	"context"
	"errors"
	"log"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"syscall"
	"time"

	"github.com/Root50199/Looted/internal/app"
)

func main() {
	dataDir := os.Getenv("LOOTED_DATA_DIR")
	if dataDir == "" {
		dataDir = "data"
	}
	if err := os.MkdirAll(dataDir, 0700); err != nil {
		log.Fatalf("create data directory: %v", err)
	}

	handler, err := app.New(filepath.Join(dataDir, "settings.json"))
	if err != nil {
		log.Fatalf("initialize Looted: %v", err)
	}

	addr := os.Getenv("LOOTED_ADDR")
	if addr == "" {
		addr = "127.0.0.1:8319"
	}
	server := &http.Server{
		Addr:              addr,
		Handler:           handler,
		ReadHeaderTimeout: 5 * time.Second,
		IdleTimeout:       60 * time.Second,
	}

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	go func() {
		<-ctx.Done()
		shutdown, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := server.Shutdown(shutdown); err != nil {
			log.Printf("shutdown Looted: %v", err)
		}
	}()

	log.Printf("Looted listening on http://%s", addr)
	if err := server.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
		log.Fatalf("serve Looted: %v", err)
	}
}
