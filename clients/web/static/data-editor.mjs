// Server-provided schemas and binding compatibility drive the type-aware controls.
export function dataEditor({
  field,
  group,
  button,
  el,
  rpc,
  base,
  catalog,
  graph,
  changed,
}) {
  const doc = graph.document;
  const primitives = [
    "string",
    "boolean",
    "integer",
    "number",
    "object",
    "array",
    "null",
    "context",
  ];
  const latest = () =>
    [...new Map((catalog.types || []).map((t) => [t.id, t])).values()].filter(
      (t) => !t.retired,
    );
  const names = () => [
    ...Object.keys(doc.localTypes || {}).map((k) => "local:" + k),
    ...latest().map((t) => "global:" + t.id),
    ...(catalog.types || []).map((t) => "global:" + t.id + "@" + t.revision),
  ];
  const shape = (type) =>
    type.includes(":")
      ? { $ref: type }
      : type === "object"
        ? { type, properties: {}, required: [], additionalProperties: false }
        : type === "array"
          ? { type, items: { type: "string" } }
          : { type };
  const resolve = (s) => {
    const seen = new Set();
    while (s?.$ref && !seen.has(s.$ref)) {
      seen.add(s.$ref);
      const key = s.$ref;
      s = key.startsWith("local:")
        ? doc.localTypes?.[key.slice(6)]
        : (catalog.types || []).findLast(
            (t) =>
              key === "global:" + t.id ||
              key === "global:" + t.id + "@" + t.revision,
          )?.schema;
    }
    return (Array.isArray(s?.type) ? s.type.includes("context") : s?.type === "context") ? {...catalog.contextStructure, ...s, properties:catalog.contextStructure?.properties, required:["messages"]} : s || {};
  };
  const primary = (s) =>
    Array.isArray(s.type) ? s.type.find((t) => t !== "null") : s.type;
  const initial = (s, depth = 0) => {
    if (depth > 12) throw Error("Type nesting limit exceeded.");
    s = resolve(s);
    if (s.enum) return s.enum[0];
    if (["object","context"].includes(primary(s)))
      return Object.fromEntries(
        (s.required || []).map((key) => [
          key,
          initial(s.properties[key], depth + 1),
        ]),
      );
    return {
      integer: 0,
      number: 0,
      string: "",
      boolean: false,
      object: {},
      array: [],
      null: null,
    }[primary(s)];
  };
  const safeName = (v) =>
    /^[A-Za-z0-9_-]{1,64}$/.test(v) &&
    !["prototype", "constructor", "__proto__"].includes(v);

  function schema(panel, name, value, save, refresh, globalOnly = false) {
    const type = value.$ref || primary(value);
    const refs = names().filter((k) => !globalOnly || k.startsWith("global:"));
    field(
      panel,
      name,
      type,
      (v) => {
        save(shape(v));
        refresh();
      },
      { options: [...new Set([...primitives, ...refs, type].filter(Boolean))] },
    );
    if (value.$ref) return;
    field(panel, "Schema description", value.description || "", (v) => {
      if (v) value.description = v;
      else delete value.description;
      save(value);
    });
    if (type !== "null")
      field(
        panel,
        "Nullable",
        Array.isArray(value.type),
        (v) => {
          value.type = v ? [type, "null"] : type;
          save(value);
          refresh();
        },
        { type: "checkbox" },
      );
    if (type === "object") {
      field(
        panel,
        "Allow additional properties",
        value.additionalProperties !== false,
        (v) => {
          value.additionalProperties = v;
          save(value);
        },
        { type: "checkbox" },
      );
      for (const [key, child] of Object.entries(value.properties || {})) {
        const box = group(panel, key);
        schema(
          box,
          "Property type",
          child,
          (v) => {
            value.properties[key] = v;
            save(value);
          },
          refresh,
          globalOnly,
        );
        field(
          box,
          "Required",
          (value.required || []).includes(key),
          (v) => {
            value.required = (value.required || []).filter((k) => k !== key);
            if (v) value.required.push(key);
            save(value);
          },
          { type: "checkbox" },
        );
        box.append(
          button("Remove property", () => {
            delete value.properties[key];
            value.required = (value.required || []).filter((k) => k !== key);
            save(value);
            refresh();
          }),
        );
      }
      const name = field(panel, "Property name", "", () => {});
      panel.append(
        button("Add property", () => {
          const key = name.value;
          if (!safeName(key) || Object.hasOwn(value.properties || {}, key))
            throw Error("Choose a unique property name.");
          value.properties ||= {};
          value.properties[key] = { type: "string" };
          save(value);
          refresh();
        }),
      );
    }
    if (type === "array")
      schema(
        group(panel, "Items"),
        "Item type",
        value.items,
        (v) => {
          value.items = v;
          save(value);
        },
        refresh,
        globalOnly,
      );
    if (type === "string")
      field(
        panel,
        "Allowed strings (one per line)",
        value.enum?.join("\n") || "",
        (v) => {
          if (v) value.enum = v.split("\n");
          else delete value.enum;
          save(value);
        },
        { type: "long" },
      );
    for (const key of {
      integer: ["minimum", "maximum"],
      number: ["minimum", "maximum"],
      array: ["maxItems"],
      string: ["maxLength"],
    }[type] || [])
      field(
        panel,
        key,
        value[key],
        (v) => {
          if (v === "") delete value[key];
          else value[key] = v;
          save(value);
        },
        { type: "number" },
      ).step = "any";
  }

  function literal(panel, name, s, value, save, refresh, depth = 0) {
    if (depth > 12) {
      panel.append(el("p", "Type nesting limit exceeded."));
      return;
    }
    s = resolve(s);
    const type = primary(s);
    if (Array.isArray(s.type)) {
      field(
        panel,
        name + " is null",
        value === null,
        (v) => {
          save(v ? null : initial(s));
          refresh();
        },
        { type: "checkbox" },
      );
      if (value === null) return;
    }
    if (s.enum) {
      field(panel, name, JSON.stringify(value), (v) => save(JSON.parse(v)), {
        options: s.enum.map((v) => [String(v), JSON.stringify(v)]),
      });
    } else if (["object","context"].includes(type)) {
      for (const [key, child] of Object.entries(s.properties || {})) {
        const box = group(panel, key);
        if (!(s.required || []).includes(key)) {
          const present = Object.hasOwn(value || {}, key);
          field(
            box,
            "Include " + key,
            present,
            (on) => {
              value = { ...value };
              if (on) value[key] = initial(child);
              else delete value[key];
              save(value);
              refresh();
            },
            { type: "checkbox" },
          );
          if (!present) continue;
        }
        literal(
          box,
          key,
          child,
          value?.[key],
          (v) => {
            value = { ...value, [key]: v };
            save(value);
          },
          refresh,
          depth + 1,
        );
      }
    } else if (type === "array") {
      (Array.isArray(value) ? value : []).forEach((item, i) => {
        const box = group(panel, name + " " + (i + 1));
        literal(
          box,
          "Item",
          s.items,
          item,
          (v) => {
            value[i] = v;
            save(value);
          },
          refresh,
          depth + 1,
        );
        box.append(
          button("Remove item", () => {
            save(value.filter((_, j) => i !== j));
            refresh();
          }),
        );
      });
      panel.append(
        button("Add item", () => {
          save([...(value || []), initial(s.items)]);
          refresh();
        }),
      );
    } else if (type !== "null") {
      const control = field(panel, name, value, (v) => save(v), {
        type:
          type === "boolean"
            ? "checkbox"
            : ["integer", "number"].includes(type)
              ? "number"
              : "text",
      });
      if (type === "number") control.step = "any";
    }
  }

  function binding(
    panel,
    name,
    s,
    b,
    save,
    row,
    refresh,
    after = false,
    any = false,
    allowAbsent = false,
    recovery = false,
  ) {
    const type = primary(resolve(s));
    const modes = any
      ? ["reference"]
      : [
          "literal",
          "reference",
          ...(type === "string" ? ["template"] : []),
          ...(["object","context"].includes(type) ? ["object"] : []),
          ...(type === "array" ? ["array"] : []),
          ...(allowAbsent ? ["optional"] : []),
          "has",
          "require",
          "safe",
          "coalesce",
          "convert",
        ];
    field(
      panel,
      name + " mode",
      b?.kind || "",
      (v) => {
        save(
          v === "literal"
            ? { kind: v, value: initial(s) }
            : v === "template"
              ? { kind: v, value: "" }
              : v === "object"
                ? { kind: v, properties: {} }
                : v === "array"
                  ? { kind: v, items: [] }
                : v === "convert"
                  ? {
                      kind: v,
                      to: ["integer", "number"].includes(type)
                        ? type
                        : "parse-json",
                      from: { kind: "literal", value: "" },
                    }
                  : { kind: v, source: "" },
        );
        refresh();
      },
      { options: [["Choose a value", ""], ...modes] },
    );
    if (!b) return;
    if (["has", "require", "safe", "coalesce", "optional"].includes(b.kind)) {
      const selected = field(
        panel,
        name + " object",
        b.source || "",
        (v) => {
          b.source = v;
          delete b.property;
          save(b);
          refresh();
        },
        { options: b.source ? [b.source] : [""] },
      );
      rpc(base, "bindings", {
        design: doc,
        activity: row.id,
        recovery,
        schema: { type: "object" },
        after: !!after,
        ...(typeof after === "string" ? { outcome: after } : {}),
      })
        .then((items) => {
          if (!selected.isConnected) return;
          const objects = items.filter(
            (item) => ["object","array","context"].includes(primary(item.schema)),
          );
          selected.replaceChildren(
            new Option("Select object", ""),
            ...objects.map((item) => new Option(item.source, item.source)),
          );
          selected.value = b.source || "";
          const selectedSchema=resolve(objects.find(item=>item.source===b.source)?.schema);
          const props=primary(selectedSchema)==="array" ? Object.fromEntries(Array.from({length:selectedSchema.maxItems ?? 256},(_,i)=>[String(i),selectedSchema.items])) : selectedSchema.properties || {};
          field(
            panel,
            name + " property",
            b.property || "",
            (v) => {
              b.property = v;
              save(b);
              refresh();
            },
            { options: ["", ...Object.keys(props)] },
          );
        })
        .catch((error) => {
          selected.title = error.message;
        });
      if (b.kind === "optional") panel.append(el("p", "An absent property is omitted. A present null remains null and must be permitted by the contract."));
      if (b.kind === "coalesce")
        binding(
          panel,
          "Fallback",
          s,
          b.fallback,
          (v) => {
            b.fallback = v;
            save(b);
          },
          row,
          refresh,
          after,
          false, false, recovery,
        );
    } else if (b.kind === "reference") {
      const control = field(
        panel,
        name + " binding",
        b.source,
        (v) => {
          save({ kind: "reference", source: v });
          refresh();
        },
        { options: b.source ? [b.source] : [["Select a source", ""]] },
      );
      rpc(base, "bindings", {
        design: doc,
        activity: row.id,
        recovery,
        schema: s,
        after: !!after,
        ...(typeof after === "string" ? { outcome: after } : {}),
      })
        .then((options) => {
          if (!control.isConnected) return;
          control.replaceChildren(new Option("Select a source", ""));
          for (const item of options) {
            const option = new Option(
              item.source + " · " + (item.schema.type || ""),
              item.source,
            );
            option.disabled = !any && !item.compatible;
            control.add(option);
          }
          if (
            b.source &&
            ![...control.options].some((o) => o.value === b.source)
          )
            control.add(new Option(b.source + " · unavailable", b.source));
          control.value = b.source;
        })
        .catch((error) => {
          control.title = error.message;
        });
    } else if (b.kind === "array") {
      (b.items || []).forEach((item, index) => {
        const box = group(panel, "Input " + (index + 1));
        binding(box, "Item", resolve(s).items, item, value => {
          b.items[index] = value; save(b);
        }, row, refresh, after, false, true, recovery);
        box.append(button("Remove input", () => {
          b.items.splice(index, 1); save(b); refresh();
        }));
        if (index > 0) box.append(button("Move input up", () => {
          [b.items[index - 1], b.items[index]] = [b.items[index], b.items[index - 1]];
          save(b); refresh();
        }));
      });
      panel.append(button("Add input", () => {
        b.items = [...(b.items || []), {kind:"literal", value:initial(resolve(s).items)}];
        save(b); refresh();
      }));
      panel.append(el("p", "Items follow this declared order, independently of execution order. Remove an input to omit it; null is an explicit value."));
    } else if (b.kind === "object") {
      for (const [key, prop] of Object.entries(resolve(s).properties || {})) {
        const box = group(panel, key);
        if (!(resolve(s).required || []).includes(key)) {
          field(box, "Include " + key, Object.hasOwn(b.properties || {}, key), on => {
            b.properties ||= {};
            if (on) b.properties[key] = {kind:"literal", value:initial(prop)};
            else delete b.properties[key];
            save(b); refresh();
          }, {type:"checkbox"});
          if (!Object.hasOwn(b.properties || {}, key)) continue;
        }
        binding(box, key, prop, b.properties?.[key], v => {
          b.properties = {...b.properties, [key]:v}; save(b);
        }, row, refresh, after, false, !(resolve(s).required || []).includes(key), recovery);
      }
    } else if (b.kind === "convert") {
      const choices = [["Parse JSON text", "parse-json"]];
      if (type === "string")
        choices.push(["Format a JSON value as text", "json-text"]);
      if (["number", "integer"].includes(type))
        choices.push(["Parse numeric text", type]);
      if (type === "integer")
        choices.push(["Convert a number to integer", "round"]);
      field(
        panel,
        "Conversion",
        b.rounding ? "round" : b.to,
        (v) => {
          const rounded = v === "round";
          save({
            kind: "convert",
            to: rounded ? "integer" : v,
            ...(rounded ? { rounding: "exact" } : {}),
            from:
              v === "json-text"
                ? { kind: "reference", source: "" }
                : { kind: "literal", value: rounded ? 0 : "" },
          });
          refresh();
        },
        { options: choices },
      );
      if (b.rounding)
        field(
          panel,
          "Rounding",
          b.rounding,
          (v) => {
            b.rounding = v;
            save(b);
          },
          { options: ["exact", "floor", "ceiling", "truncate"] },
        );
      binding(
        group(panel, "Source value"),
        "Source",
        { type: b.rounding ? "number" : "string" },
        b.from,
        (v) => {
          b.from = v;
          save(b);
        },
        row,
        refresh,
        after,
        b.to === "json-text",
        false, recovery,
      );
    } else if (b.kind === "template") {
      const input = field(
        panel,
        name,
        b.value,
        (v) => save({ kind: "template", value: v }),
        { type: "long" },
      );
      const picker = field(
        panel,
        name + " reference",
        "",
        (source) => {
          if (!source) return;
          input.setRangeText(
            "{{" + source + "}}",
            input.selectionStart,
            input.selectionEnd,
            "end",
          );
          save({ kind: "template", value: input.value });
          picker.value = "";
        },
        { options: [["Insert reference", ""]] },
      );
      rpc(base, "bindings", {
        design: doc,
        activity: row.id,
        recovery,
        schema: { type: "string" },
        after: !!after,
        ...(typeof after === "string" ? { outcome: after } : {}),
      })
        .then((items) =>
          items.forEach((item) =>
            picker.add(
              new Option(item.source + " · " + item.schema.type, item.source),
            ),
          ),
        )
        .catch((error) => {
          picker.title = error.message;
        });
    } else
      literal(
        panel,
        name,
        s,
        b.value,
        (v) => save({ kind: "literal", value: v }),
        refresh,
      );
  }

  function variables(panel, refresh) {
    for (const v of doc.data.variables) {
      const box = group(panel, v.name + " · " + v.scope);
      field(box, "Display name", v.displayName || v.name, (s) => {
        v.displayName = s;
        changed();
      });
      schema(
        box,
        "Variable type",
        v.schema,
        (s) => {
          v.schema = s;
          changed();
        },
        refresh,
      );
      field(
        box,
        "Scope",
        v.scope,
        (s) => {
          v.scope = s;
          changed();
          refresh();
        },
        { options: ["run", "session"] },
      );
      field(box, "Description", v.description, (s) => {
        v.description = s;
        changed();
      });
      field(
        box,
        "Initialise",
        Object.hasOwn(v, "initialValue"),
        (on) => {
          if (on) v.initialValue = initial(v.schema);
          else delete v.initialValue;
          changed();
          refresh();
        },
        { type: "checkbox" },
      );
      if (Object.hasOwn(v, "initialValue"))
        literal(
          box,
          "Initial value",
          v.schema,
          v.initialValue,
          (x) => {
            v.initialValue = x;
            changed();
          },
          refresh,
        );
      box.append(
        button("Remove variable", () => {
          doc.data.variables = doc.data.variables.filter((item) => item !== v);
          changed();
          refresh();
        }),
      );
    }
    const name = field(panel, "New variable name", "", () => {});
    const type = field(panel, "New variable type", "integer", () => {}, {
      options: [...primitives, ...names()],
    });
    panel.append(
      button("Add variable", () => {
        if (
          !safeName(name.value) ||
          doc.data.variables.some((v) => v.name === name.value)
        )
          throw Error("Choose a unique variable name.");
        doc.data.variables.push({
          name: name.value,
          scope: "run",
          schema: shape(type.value),
        });
        changed();
        refresh();
      }),
    );
  }

  function types(panel, refresh) {
    for (const [key, s] of Object.entries(doc.localTypes || {})) {
      const box = group(panel, key);
      schema(
        box,
        "Type",
        s,
        (v) => {
          doc.localTypes[key] = v;
          changed();
        },
        refresh,
      );
      box.append(
        button("Register globally", async () => {
          await rpc(base, "type-register", {
            id: key,
            description: s.description || "",
            schema: s,
          });
          catalog.types = await rpc(base, "type-list");
          refresh();
        }),
        button("Remove local type", () => {
          delete doc.localTypes[key];
          changed();
          refresh();
        }),
      );
    }
    const name = field(panel, "New local type name", "", () => {});
    panel.append(
      button("Create local type", () => {
        if (
          !safeName(name.value) ||
          Object.hasOwn(doc.localTypes || {}, name.value)
        )
          throw Error("Choose a unique type name.");
        doc.localTypes = { ...doc.localTypes, [name.value]: shape("object") };
        changed();
        refresh();
      }),
    );
    for (const t of catalog.types || []) {
      const box = group(
        panel,
        t.id + " · revision " + t.revision + (t.retired ? " · retired" : ""),
      );
      box.append(
        el("p", t.description),
        el("pre", JSON.stringify(t.schema, null, 2)),
      );
      if (latest().includes(t))
        box.append(
          button("Retire type", async () => {
            await rpc(base, "type-retire", { id: t.id });
            catalog.types = await rpc(base, "type-list");
            refresh();
          }),
        );
    }
  }
  return { schema, binding, variables, types, resolve, initial, literal };
}
