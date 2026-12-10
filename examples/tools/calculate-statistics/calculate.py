import json
import statistics
import sys

values = json.load(sys.stdin)["values"]
json.dump({"mean": statistics.mean(values), "median": statistics.median(values)}, sys.stdout, allow_nan=False)
