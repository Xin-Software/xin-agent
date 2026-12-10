"""Convert a legacy text-only workflow design to a new, editable v2 draft on stdout."""

import argparse
import json
import re
import sys
from pathlib import Path


def migrate(design, identifier):
    if design.get("data") or design.get("callable") or identifier == design["id"]:
        raise ValueError("Choose a new identifier and a legacy, non-callable source.")
    if not re.fullmatch(r"[A-Za-z0-9_-]{1,64}", identifier):
        raise ValueError("Invalid new workflow identifier.")
    variables = {}
    for row in design["rows"]:
        kind = row["kind"]
        if kind not in ("Text input", "Choice", "Set variable", "Inference", "Agent"):
            raise ValueError(f"{row['id']} requires a decision about its output type.")
        if any(row.get(k) for k in ("schema", "tools", "operand", "configuration")):
            raise ValueError(
                f"{row['id']} requires a decision about its data contract."
            )
        if "{{" in json.dumps(row):
            raise ValueError(
                f"{row['id']} requires an explicit choice of reference or text template."
            )
        if kind == "Set variable":
            if row.get("op") != "set" or row.get("variableScope") == "session":
                raise ValueError(
                    f"{row['id']} requires a decision about arithmetic or session continuity."
                )
            name = row["variable"]
            variables[name] = {
                "name": name,
                "scope": "run",
                "schema": {"type": "string"},
            }
        if kind in ("Set variable", "Agent", "Inference"):
            row["value"] = {"kind": "literal", "value": row["text"]}
            row["text"] = ""
        for route in row["routes"]:
            if route["id"] == "failed" or route.get("value") == "":
                raise ValueError(
                    f"{row['id']} requires a decision about its terminal or failure route."
                )
            if route.get("value") is not None:
                if route["to"] != "$finish":
                    raise ValueError(
                        f"{row['id']} requires an explicit destination binding."
                    )
                route["return"] = {"kind": "literal", "value": route.pop("value")}
    design.update(
        id=identifier,
        data={
            "version": 2,
            "variables": list(variables.values()),
            "result": {"type": "string"},
        },
    )
    return design


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("design", type=Path)
    parser.add_argument("new_identifier")
    args = parser.parse_args()
    try:
        print(
            json.dumps(
                migrate(json.loads(args.design.read_text()), args.new_identifier),
                indent=2,
            )
        )
    except (KeyError, ValueError, TypeError) as error:
        sys.exit(str(error))
