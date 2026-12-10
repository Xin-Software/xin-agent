import json
import sys

text = json.load(sys.stdin)["description"].strip()
json.dump({"summary": text} if any(character.isalnum() for character in text) else {}, sys.stdout)
