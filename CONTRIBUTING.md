# Contributing

## Development setup

Install the exact .NET SDK pinned in `global.json` and Python 3.12:

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install websocket-client==1.9.0
./scripts/qualify.sh
```

Production code is in `src/`, application tests in `tests/`, independent framework probes in `tests/qualification/` and web code in `clients/web/`.

## Documentation

- User-facing behavior belongs in `docs/`.
- Durable implementation knowledge belongs in `engineering/`.
- Source code is authoritative for implementation details.
- GitHub issues track outstanding work; Git history is the archive for obsolete records.

Read [engineering architecture](engineering/architecture/README.md) before changing execution, persistence, module or resource boundaries. Read [building and qualification](docs/development.md) before adding or changing a test or benchmark.
