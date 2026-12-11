"""Bounded public inspection queries shared by qualification journeys."""


def records(api, execution, category="occurrences"):
    items = []
    cursor = None
    while True:
        args = dict(executionId=execution, limit=100)
        if cursor:
            args["after"] = cursor
        page = api("execution/" + category, **args)
        items.extend(page["items"])
        cursor = page["nextCursor"]
        if cursor is None:
            return items


def occurrence(api, execution, activity):
    return [item for item in records(api, execution) if item["activityId"] == activity]
