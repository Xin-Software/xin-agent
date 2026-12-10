package main

import (
	"slices"
	"strings"
)

// Build navigation from the catalogue visible to this principal. Keep Tools
// reachable on a new installation so the first package can be registered.
func (p *page) selectResourceType(requested string) {
	groups := make(map[string][]M)
	if p.ValueSchemas {
		groups["type"] = nil
	}
	if p.ToolRegistration {
		groups["tool"] = nil
	}
	for _, item := range p.Items {
		kind := text(item, "type")
		if kind != "" {
			groups[kind] = append(groups[kind], item)
		}
	}
	labels := map[string]string{
		"tool": "Tools", "type": "Types", "activity": "Activities", "model": "Models", "provider": "Providers",
		"skill": "Skills", "command": "Commands", "workflow": "Workflows", "workspace": "Workspaces",
		"workspace-write": "Workspace write access", "process": "Processes", "sandbox": "Sandboxes",
	}
	for kind := range groups {
		label := labels[kind]
		if label == "" {
			label = strings.Title(strings.NewReplacer("-", " ", "_", " ").Replace(kind))
		}
		p.ResourceTabs = append(p.ResourceTabs, resourceTab{kind, label})
	}
	slices.SortFunc(p.ResourceTabs, func(a, b resourceTab) int {
		if a.Kind == "tool" && b.Kind != "tool" {
			return -1
		}
		if b.Kind == "tool" && a.Kind != "tool" {
			return 1
		}
		if byLabel := strings.Compare(a.Label, b.Label); byLabel != 0 {
			return byLabel
		}
		return strings.Compare(a.Kind, b.Kind)
	})
	if _, ok := groups[requested]; !ok && len(p.ResourceTabs) > 0 {
		requested = p.ResourceTabs[0].Kind
	}
	p.ResourceType = requested
	p.Items = groups[requested]
}
