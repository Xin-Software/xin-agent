"""Execution records with optional payloads and native history disabled.

Reuses the native background/recovery qualification, then inspects the resulting
records directly through the public protocol and verifies the diagnostic sinks.
"""
import json
import sqlite3
import sys
import tempfile
from pathlib import Path
import workflow_background as background
from workflow_invocation import host


def exercise(state):
    def quiet_host(*args, **kwargs):
        kwargs['configuration'] = dict(kwargs.get('configuration') or {}, XIN_CAPTURE_EVIDENCE='false', XIN_ENGINE_DIAGNOSTICS='false')
        return host(*args, **kwargs)
    background.base_host = quiet_host
    background.exercise(state)
    with quiet_host(state, False, binary=background.BINARY) as api:
        page = api('execution/list', limit=2)
        assert len(page['items']) == 2 and page['nextCursor']
        following = api('execution/list', limit=2, after=page['nextCursor'])
        assert not set(r['id'] for r in page['items']) & set(r['id'] for r in following['items'])
        records = api('execution/list', limit=100)['items']
        seen_phases = False
        for execution in records:
            rid = execution['id']
            detail = api('execution/detail', executionId=rid)
            assert detail['id'] == rid and detail['workflowRevision']
            occurrences = api('execution/occurrences', executionId=rid, limit=100)['items']
            assert len({o['id'] for o in occurrences}) == len(occurrences)
            assert not any(o['activityId'].endswith('__operation') for o in occurrences)
            for occurrence in occurrences:
                assert api('execution/occurrence', executionId=rid, occurrenceId=occurrence['id']) == occurrence
                seen_phases |= occurrence['phases'].get('background') is not None
                evidence = api('execution/value-evidence', executionId=rid, occurrenceId=occurrence['id'], direction='output', portId='result')
                assert evidence['availability'] in ('notCaptured', 'unavailable') and evidence['value'] is None
        assert seen_phases
    with sqlite3.connect(state/'elsa.db') as db:
        assert db.execute('SELECT count(*) FROM ActivityExecutionRecords').fetchone()[0] == 0
        assert db.execute('SELECT count(*) FROM WorkflowExecutionLogRecords').fetchone()[0] == 0
        assert db.execute('SELECT count(*) FROM WorkflowInstances').fetchone()[0] > 0
    with sqlite3.connect(state/'xin.db') as db:
        assert db.execute('SELECT count(*) FROM occurrence_evidence WHERE value IS NOT NULL').fetchone()[0] == 0
        assert not db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name IN ('journal','payloads')").fetchall()
        assert db.execute('SELECT count(*) FROM model_evidence WHERE parts IS NOT NULL').fetchone()[0] == 0
    print('Structured records, background ownership, bounded inspection and evidence-independent recovery passed')


if __name__ == '__main__':
    if len(sys.argv) > 1:
        destination = Path(sys.argv[1]); destination.mkdir(parents=True, mode=0o700)
        exercise(destination)
    else:
        with tempfile.TemporaryDirectory() as destination:
            exercise(Path(destination))
