package main

import (
	"strconv"
	"strings"
)

const (
	DefaultMelodyBrainURL = "http://melodybrain:8080"
	DefaultServerID       = "navidrome"
	DefaultServerName     = "Navidrome"
	DefaultPluginVersion  = "0.1.0"
	DefaultTimeoutMs      = 4000
)

// Config holds normalized plugin configuration values from Navidrome.
type Config struct {
	MelodyBrainURL      string
	ServerID            string
	ServerName          string
	AutoPrefetchMissing bool
	EnableScrobbling    bool
	EnableLibrarySync   bool
}

// ConfigReader reads string configuration keys from the host.
type ConfigReader func(key string) (string, bool)

// LoadConfig reads plugin settings and applies safe defaults.
func LoadConfig(get ConfigReader) Config {
	cfg := Config{
		MelodyBrainURL:      DefaultMelodyBrainURL,
		ServerID:            DefaultServerID,
		ServerName:          DefaultServerName,
		AutoPrefetchMissing: false,
		EnableScrobbling:    true,
		EnableLibrarySync:   true,
	}
	if get == nil {
		return cfg
	}

	if v, ok := get("melodybrain_url"); ok {
		v = strings.TrimRight(strings.TrimSpace(v), "/")
		if v != "" {
			cfg.MelodyBrainURL = v
		}
	}
	if v, ok := get("server_id"); ok {
		v = strings.TrimSpace(v)
		if v != "" {
			cfg.ServerID = v
		}
	}
	if v, ok := get("server_name"); ok {
		v = strings.TrimSpace(v)
		if v != "" {
			cfg.ServerName = v
		}
	}
	if v, ok := get("auto_prefetch_missing"); ok {
		if parsed, err := parseBool(v); err == nil {
			cfg.AutoPrefetchMissing = parsed
		}
	}
	if v, ok := get("enable_scrobbling"); ok {
		if parsed, err := parseBool(v); err == nil {
			cfg.EnableScrobbling = parsed
		}
	}
	if v, ok := get("enable_library_sync"); ok {
		if parsed, err := parseBool(v); err == nil {
			cfg.EnableLibrarySync = parsed
		}
	}

	return cfg
}

func parseBool(raw string) (bool, error) {
	return strconv.ParseBool(strings.TrimSpace(strings.ToLower(raw)))
}
