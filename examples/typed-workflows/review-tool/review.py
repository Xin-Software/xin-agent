import json
import sys

description = json.load(sys.stdin)["description"]
findings = [] if description.strip() else ["Describe the change."]
json.dump({"accepted": not findings, "summary": description, "findings": findings}, sys.stdout)
