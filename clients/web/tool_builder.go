package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"strconv"
	"strings"

	"github.com/BurntSushi/toml"
)

// Build the same bounded package that an operator can import. The execution
// server validates its manifest, fingerprints the runtime and owns registration.
func authoredTool(r *http.Request) (M, error) {
	if err := r.ParseMultipartForm(128 << 10); err != nil {
		return nil, errors.New("The tool form exceeds the upload limit.")
	}
	value := r.PostFormValue
	timeout, err := strconv.Atoi(value("timeout"))
	if err != nil || timeout < 1 || timeout > 30 {
		return nil, errors.New("Choose a timeout from 1 to 30 seconds.")
	}
	schema := func(key string) (M, error) {
		var obj M
		raw := []byte(value(key))
		if len(raw) > 16384 || json.Unmarshal(raw, &obj) != nil || !validToolSchema(obj, 0) {
			return nil, errors.New("Check the " + key + " fields. Schemas support up to five nested levels and 32 fields per object.")
		}
		return obj, nil
	}
	input, err := schema("input")
	if err != nil {
		return nil, err
	}
	if input["type"] != "object" && input["type"] != "schema" {
		return nil, errors.New("Tool inputs must be named fields.")
	}
	execution := M{"timeout_seconds": timeout}
	manifest := M{
		"schema_version": 1,
		"tool":           M{"name": value("name"), "description": value("description"), "version": value("version"), "category": value("category")},
		"permissions":    M{"workspace": value("workspace"), "network": "none", "approval": value("approval") == "on"},
		"execution":      execution, "input": input,
	}
	args := M{}
	switch value("mode") {
	case "python":
		source := []byte(strings.ReplaceAll(value("source"), "\r\n", "\n"))
		if len(source) == 0 || len(source) > 65536 {
			return nil, errors.New("Enter a Python script up to 64 KiB.")
		}
		output, err := schema("output")
		if err != nil {
			return nil, err
		}
		manifest["output"] = output
		execution["protocol"], execution["executable"], execution["script"] = "json-stdio", "python3", "tool.py"
		execution["arguments"] = []string{"-I", "tool.py"}
		args["filename"], args["implementation"] = "tool.py", source
	case "command", "packaged":
		execution["protocol"], execution["executable"] = "command", value("program")
		if value("mode") == "packaged" {
			file, header, err := r.FormFile("entry")
			if err != nil {
				return nil, errors.New("Choose an executable file.")
			}
			defer file.Close()
			data, err := io.ReadAll(io.LimitReader(file, 65537))
			if err != nil || len(data) == 0 || len(data) > 65536 {
				return nil, errors.New("Choose a nonempty executable up to 64 KiB.")
			}
			execution["executable"] = "./" + header.Filename
			execution["protocol"] = value("protocol")
			args["filename"], args["implementation"] = header.Filename, data
			if value("protocol") == "json-stdio" {
				output, err := schema("output")
				if err != nil {
					return nil, err
				}
				manifest["output"] = output
			}
		}
		argv := []string{}
		for _, line := range strings.Split(strings.ReplaceAll(value("arguments"), "\r\n", "\n"), "\n") {
			if line != "" {
				argv = append(argv, line)
			}
		}
		execution["arguments"] = argv
		if field := value("stdin"); field != "" {
			execution["stdin_field"] = field
		}
	default:
		return nil, errors.New("Choose a supported implementation.")
	}
	var encoded bytes.Buffer
	if err := toml.NewEncoder(&encoded).Encode(manifest); err != nil || encoded.Len() > 16384 {
		return nil, errors.New("The tool definition exceeds the supported manifest format or size.")
	}
	args["manifest"] = encoded.Bytes()
	return args, nil
}

func validToolSchema(node map[string]any, depth int) bool {
	if depth > 5 {
		return false
	}
	switch node["type"] {
	case "schema":
		_, ok := node["contract"].(map[string]any)
		return depth == 0 && ok && len(node) == 2
	case "string", "number", "boolean":
		return len(node) == 1
	case "array":
		item, ok := node["items"].(map[string]any)
		return ok && len(node) == 2 && validToolSchema(item, depth+1)
	case "object":
		fields, ok := node["properties"].(map[string]any)
		if !ok || len(node) != 2 || len(fields) > 32 {
			return false
		}
		for _, field := range fields {
			child, ok := field.(map[string]any)
			if shorthand, isString := field.(string); isString {
				child, ok = M{"type": shorthand}, true
			}
			if !ok || !validToolSchema(child, depth+1) {
				return false
			}
		}
		return true
	}
	return false
}
