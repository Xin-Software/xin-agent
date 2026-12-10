import json
import sys

json.dump(json.load(sys.stdin)["summary"], sys.stdout)
