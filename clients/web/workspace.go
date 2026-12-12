package main

import (
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/url"
	"slices"
	"strconv"
	"strings"
)

func (a *app) workspace(w http.ResponseWriter, r *http.Request) {
	a.renderWorkspace(w, r, "")
}

func (a *app) renderWorkspace(w http.ResponseWriter, r *http.Request, notice string) {
	area := r.PathValue("area")
	if area == "conversations" { // Support bookmarks from v0.4.0.
		area = "sessions"
	}
	p := a.page(strings.Title(area))
	p.Notice = notice
	p.Role = r.PathValue("role")
	p.Base = "/s/" + r.PathValue("server") + "/" + p.Role
	s, ctx, done, e := a.socket(r)
	if e != nil {
		p.Error = e.Error()
		render(w, r, p)
		return
	}
	defer done()
	p.Connected = true
	p.ContextStructure = s.Caps.ContextStructure
	p.Author = slices.Contains(s.Caps.Features, "workflow-authoring")
	call := func(method string, params, out any) {
		if p.Error == "" {
			if e := s.Call(ctx, method, params, out); e != nil {
				p.Error = e.Error()
			}
		}
	}
	var interactions []M
	call("interaction/list", nil, &interactions)
	for _, i := range interactions {
		if i["state"] == "pending" {
			p.Pending = append(p.Pending, i)
		}
	}
	p.PendingCount = len(p.Pending)
	q := r.URL.Query()
	id := q.Get("id")
	switch area {
	case "workflows":
		call("workflow/list", nil, &p.Workflows)
		if p.Role == "operator" && p.Author {
			var cat struct{ Workflows []string }
			call("workflow/manage/list", nil, &cat)
			for _, n := range cat.Workflows {
				p.Items = append(p.Items, M{"name": n})
			}
			p.Editor = q.Has("id")
			p.Heading = id
		}
	case "sessions":
		if slices.Contains(s.Caps.Features, "session-workspaces") {
			var resources []M
			call("resource/list", nil, &resources)
			for _, resource := range resources {
				if text(resource, "type") == "workspace" {
					p.Workspaces = append(p.Workspaces, resource)
				}
			}
		}
		p.Archived = q.Get("archived") == "true"
		call("session/list", M{"archived": p.Archived}, &p.Items)
		call("workflow/list", nil, &p.Workflows)
		if id != "" {
			args := M{"sessionId": id}
			call("session/get", args, &p.Session)
			if test := q.Get("tool"); test != "" && text(p.Session, "workflow") == "tool-test" && slices.Contains(s.Caps.Features, "registered-tools") {
				var tools []M
				call("tool/list", nil, &tools)
				for _, tool := range tools {
					if text(tool, "id") == test {
						p.TestTool = tool
						break
					}
				}
			}
			call("session/transcript", args, &p.Turns)
			for _, turn := range p.Turns {
				activity, _ := turn["activity"].([]any)
				var actions []string
				for _, entry := range activity {
					label, ok := entry.(string)
					if !ok {
						continue
					}
					kind, tool, _ := strings.Cut(label, " ")
					switch kind {
					case "tool.started":
						if tool != "" {
							actions = append(actions, "Started "+tool)
						}
					case "tool.completed":
						if tool != "" {
							actions = append(actions, "Completed "+tool)
						}
					case "tool.failed":
						if tool != "" {
							actions = append(actions, "Failed "+tool)
						}
					case "tool.proposed":
						if tool != "" {
							actions = append(actions, "Awaiting approval for "+tool)
						}
					}
				}
				if len(actions) > 0 {
					turn["actions"] = actions
					turn["lastAction"] = actions[len(actions)-1]
				}
			}
			if n := len(p.Turns); n > 0 {
				p.Run = text(p.Turns[n-1], "runId")
				if live(text(p.Turns[n-1], "state")) {
					p.Stream = p.Run
				}
			}
		}
	case "executions":
		var executions struct {
			Items      []M
			NextCursor string
		}
		listArgs := M{}
		if after := q.Get("after"); after != "" {
			listArgs["after"] = after
		}
		call("execution/list", listArgs, &executions)
		p.ExecutionCursor = executions.NextCursor
		p.Items = executions.Items
		if id != "" {
			args := M{"runId": id}
			call("execution/detail", M{"executionId": id}, &p.Detail)
			var occurrences struct {
				Items      []M
				NextCursor string
			}
			recordArgs := M{"executionId": id}
			if after := q.Get("occurrencesAfter"); after != "" {
				recordArgs["after"] = after
			}
			call("execution/occurrences", recordArgs, &occurrences)
			p.Visits = occurrences.Items
			p.RecordCursor = occurrences.NextCursor
			if occurrence := q.Get("occurrence"); occurrence != "" {
				var selected M
				call("execution/occurrence", M{"executionId": id, "occurrenceId": occurrence}, &selected)
				ports := []struct{ direction, id string }{{"input", "input"}, {"input", "operand"}}
				if text(selected, "resultCase") == "failure" || text(selected, "resultCase") == "cancelled" {
					ports = append(ports, struct{ direction, id string }{"output", "operational"})
				} else if outcomes, ok := selected["outcomes"].([]any); ok {
					for _, outcome := range outcomes {
						if port, ok := outcome.(string); ok {
							ports = append(ports, struct{ direction, id string }{"output", port})
						}
					}
				}
				for _, port := range ports {
					var evidence M
					call("execution/value-evidence", M{"executionId": id, "occurrenceId": occurrence, "direction": port.direction, "portId": port.id}, &evidence)
					p.ValueEvidence = append(p.ValueEvidence, evidence)
				}
			}
			var tools struct {
				Items      []M
				NextCursor string
			}
			toolArgs := M{"executionId": id}
			if after := q.Get("toolsAfter"); after != "" {
				toolArgs["after"] = after
			}
			call("execution/tools", toolArgs, &tools)
			p.Tools = tools.Items
			if invocation := q.Get("toolInvocation"); invocation != "" {
				call("execution/tool-evidence", M{"executionId": id, "invocationId": invocation}, &p.ToolEvidence)
			}
			p.ToolCursor = tools.NextCursor
			var children struct {
				Items      []M
				NextCursor string
			}
			childArgs := M{"executionId": id}
			if after := q.Get("childrenAfter"); after != "" {
				childArgs["after"] = after
			}
			call("execution/children", childArgs, &children)
			p.Children = children.Items
			p.ChildCursor = children.NextCursor
			call("usage/get", args, &p.Usage)
			p.Run = id
			if slices.Contains(s.Caps.Features, "tool-artifacts") {
				call("execution/artifacts", args, &p.Artifacts)
				if artifact := q.Get("artifact"); artifact != "" {
					offset, _ := strconv.Atoi(q.Get("offset"))
					call("execution/artifact", M{"runId": id, "artifactId": artifact, "offset": offset}, &p.Artifact)
					p.NextOffset = offset + 4096
				}
			}
			p.PromptSupport = slices.Contains(s.Caps.Features, "model-evidence")
			if p.PromptSupport {
				var models struct {
					Items      []M
					NextCursor string
				}
				modelArgs := M{"executionId": id}
				if after := q.Get("modelsAfter"); after != "" {
					modelArgs["after"] = after
				}
				call("execution/models", modelArgs, &models)
				p.ModelCalls = models.Items
				p.ModelCursor = models.NextCursor
				if p.Attempt = q.Get("attempt"); p.Attempt != "" {
					for _, direction := range []string{"request", "response"} {
						var evidence M
						call("execution/model-evidence", M{"executionId": id, "invocationId": p.Attempt, "direction": direction}, &evidence)
						p.ModelEvidence = append(p.ModelEvidence, evidence)
					}
				}
			}
			if live(text(p.Detail, "status")) {
				p.Stream = id
			}
		}
	case "interactions":
	case "resources":
		p.ValueSchemas = slices.Contains(s.Caps.Features, "value-schemas-v1")
		p.ToolRegistration = slices.Contains(s.Caps.Features, "tool-registration")
		if tool := q.Get("registered"); tool != "" && p.Role == "operator" {
			p.Notice = "Registered " + tool + ". Restart the execution server to activate it and configure the tool grant for workflows that need it."
			if q.Get("active") == "true" {
				p.Notice = tool + " is already registered and active."
			}
		}
		call("resource/list", nil, &p.Items)
		if p.Role == "operator" && slices.Contains(s.Caps.Features, "registered-tools") {
			var tools []M
			call("tool/list", nil, &tools)
			for _, item := range p.Items {
				if text(item, "type") == "workspace" {
					p.Workspaces = append(p.Workspaces, item)
				}
				for _, tool := range tools {
					if text(tool, "type") == text(item, "type") && text(tool, "revision") == text(item, "revision") {
						caps, _ := tool["capabilities"].(map[string]any)
						if caps != nil && text(caps, "name") == text(item, "id") {
							item["testBinding"] = text(tool, "id")
							item["capabilities"] = caps
							break
						}
					}
				}
			}
		}
		if p.Role == "operator" && p.Author {
			var catalog struct {
				Blocks []struct {
					Kind            string
					Inputs, Outputs []string
				}
			}
			call("workflow/manage/list", nil, &catalog)
			for _, b := range catalog.Blocks {
				p.Items = append(p.Items, M{"type": "activity", "id": b.Kind, "description": strings.Join(b.Inputs, ", ") + " → " + strings.Join(b.Outputs, ", ")})
			}
		}
		kind := q.Get("type")
		if kind == "" && id != "" {
			kind = "provider"
		} // Existing model discovery bookmarks.
		p.selectResourceType(kind)
		if p.ResourceType == "type" {
			call("type/list", nil, &p.Items)
			for _, item := range p.Items {
				item["capabilities"] = item["schema"]
			}
		}
		if p.ResourceType == "provider" && id != "" {
			call("models/list", M{"provider": id}, &p.Detail)
		}
	default:
		http.NotFound(w, r)
		return
	}
	if area == "executions" || area == "sessions" {
		p.Pending = nil
		if p.Run != "" {
			var pending []M
			call("interaction/list", M{"runId": p.Run}, &pending)
			for _, req := range pending {
				if req["state"] == "pending" {
					p.Pending = append(p.Pending, req)
				}
			}
		}
	}
	render(w, r, p)
}
func live(s string) bool {
	return !slices.Contains([]string{"completed", "failed", "cancelled", "interrupted", "uncertain"}, s)
}
func (a *app) action(w http.ResponseWriter, r *http.Request) {
	s, ctx, done, e := a.socket(r)
	if e != nil {
		http.Error(w, e.Error(), 409)
		return
	}
	defer done()
	v := r.PostFormValue
	id := v("id")
	args := M{"sessionId": id}
	dest := "sessions?id=" + url.QueryEscape(id)
	method := r.PathValue("action")
	returnRole := r.PathValue("role")
	var result M
	switch method {
	case "tool-create", "tool-register":
		if returnRole != "operator" || !slices.Contains(s.Caps.Features, "tool-registration") {
			http.Error(w, "Tool registration requires operator access on a compatible server.", http.StatusForbidden)
			return
		}
		if method == "tool-create" {
			args, e = authoredTool(r)
		} else {
			args, e = toolUpload(r)
		}
		if e == nil {
			e = s.Call(ctx, "tool/register", args, &result)
		}
		if e != nil {
			if method == "tool-create" {
				http.Error(w, e.Error(), http.StatusUnprocessableEntity)
				return
			}
			r.SetPathValue("area", "resources")
			w.Header().Set("Content-Type", "text/html; charset=utf-8")
			w.WriteHeader(http.StatusUnprocessableEntity)
			a.renderWorkspace(w, r, "Registration failed. "+e.Error())
			return
		}
		dest := "/s/" + r.PathValue("server") + "/operator/resources?type=tool&registered=" + url.QueryEscape(text(result, "id"))
		if restart, ok := result["restartRequired"].(bool); ok && !restart {
			dest += "&active=true"
		}
		http.Redirect(w, r, dest, http.StatusSeeOther)
		return
	case "tool-test":
		if pRole := r.PathValue("role"); pRole != "operator" {
			http.Error(w, "Operator required", 403)
			return
		}
		method = "workflow/manage/tool-test-session"
		args = M{"tool": v("tool")}
		if workspace := v("workspaceId"); workspace != "" {
			args["workspaceId"] = workspace
		}
	case "start":
		method = "session/start"
		args = M{"workflow": v("workflow")}
		if workspace := v("workspaceId"); workspace != "" {
			args["workspaceId"] = workspace
		}
	case "rename":
		method = "session/rename"
		args["title"] = v("title")
	case "archive":
		method = "session/archive"
		args["archived"] = v("archive") == "true"
		dest = "sessions"
	case "attach":
		method = "session/attach"
		args["name"] = v("name")
		args["text"] = v("text")
	case "submit", "authorize-entry":
		if method == "submit" {
			method = "run/submit"
		} else {
			method = "run/authorize-entry"
			dest = ""
			if r.PathValue("role") != "operator" {
				http.Error(w, "Operator required", 403)
				return
			}
		}
		args["idempotencyKey"] = v("key")
		if v("typedValue") != "" {
			args["input"] = M{"value": json.RawMessage(v("typedValue"))}
		} else if v("prompt") != "" {
			args["input"] = M{"value": v("prompt")}
		}
	case "cancel":
		method = "run/cancel"
		args = M{"runId": id}
		dest = "executions?id=" + url.QueryEscape(id)
	case "respond":
		method = "interaction/respond"
		rev, _ := strconv.Atoi(v("revision"))
		var val any = v("answer")
		if v("typedValue") != "" {
			val = json.RawMessage(v("typedValue"))
		} else if v("kind") == "structured" {
			val = M{"answer": val}
		}
		args = M{"interactionId": id, "expectedRevision": rev, "idempotencyKey": v("key"), "response": val}
		dest = "interactions"
		if session := v("session"); identifier.MatchString(session) {
			dest = "sessions?id=" + url.QueryEscape(session)
		} else if execution := v("execution"); identifier.MatchString(execution) {
			dest = "executions?id=" + url.QueryEscape(execution)
		}
		// A runner can answer through an explicitly unlocked operator connection.
		if v("returnRole") == "runner" {
			returnRole = "runner"
		}
	default:
		http.NotFound(w, r)
		return
	}
	if e = s.Call(ctx, method, args, &result); e != nil {
		http.Error(w, e.Error(), 422)
		return
	}
	base := "/s/" + r.PathValue("server") + "/" + returnRole + "/"
	if method == "session/start" {
		dest = "sessions?id=" + url.QueryEscape(text(result, "sessionId"))
	}
	if method == "workflow/manage/tool-test-session" {
		dest = "sessions?id=" + url.QueryEscape(text(result, "sessionId")) + "&tool=" + url.QueryEscape(v("tool"))
	}
	if dest == "" {
		base = "/s/" + r.PathValue("server") + "/runner/"
		dest = "sessions?id=" + url.QueryEscape(id)
	}
	http.Redirect(w, r, base+dest, 303)
}

func toolUpload(r *http.Request) (M, error) {
	if err := r.ParseMultipartForm(128 << 10); err != nil {
		return nil, errors.New("Choose a tool.toml and its optional implementation file (80 KiB total).")
	}
	args := M{}
	for field, limit := range map[string]int64{"manifest": 16384, "implementation": 65536} {
		files := r.MultipartForm.File[field]
		if field == "implementation" && len(files) == 0 {
			continue
		}
		if len(files) != 1 || files[0].Size > limit {
			return nil, errors.New("Choose one manifest up to 16 KiB and one optional implementation up to 64 KiB.")
		}
		f, err := files[0].Open()
		if err != nil {
			return nil, err
		}
		data, err := io.ReadAll(io.LimitReader(f, limit+1))
		f.Close()
		if err != nil || int64(len(data)) > limit {
			return nil, errors.New("Could not read the selected file within the size limit.")
		}
		args[field] = data
		if field == "implementation" {
			args["filename"] = files[0].Filename
		}
	}
	return args, nil
}
