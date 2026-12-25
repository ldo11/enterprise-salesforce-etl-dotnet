# Pytest Adapter

Default adapter for Python unit, integration, API (FastAPI/Flask/Django), and CLI tests.

## 1. Traceability Tagging Convention

Python function names cannot contain `[` or `]`. Use a custom `@pytest.mark.trace("REQ-###", "TC-###")` marker paired with a tiny `conftest.py` hook that records both `req_ids` and `tc_id` as JUnit `<property>` entries:

```python
@pytest.mark.trace("REQ-001", "TC-001")
def test_create_task_valid(client):
    resp = client.post("/api/tasks", json={"title": "Ship release"})
    assert resp.status_code == 201
```

`tools/quality.py` natively reads `<properties><property name="req_ids" value="REQ-001"/><property name="tc_id" value="TC-001"/></properties>` as well as bracketed tags in `name`/`classname`.

## 2. `conftest.py` JUnit Property Hook

```python
def pytest_collection_modifyitems(items):
    for item in items:
        mark = item.get_closest_marker("trace")
        if mark and len(mark.args) >= 2:
            req_id, tc_id = mark.args[0], mark.args[1]
            item.user_properties.append(("req_ids", req_id))
            item.user_properties.append(("tc_id", tc_id))
```

*(Support multiple requirements via `req_ids="REQ-001,REQ-002"` or variadic args: `mark.args[:-1]` for REQs, `mark.args[-1]` for TC.)*

## 3. `pytest.ini` Configuration

```ini
[pytest]
markers =
    trace(req_id, tc_id): Link test to requirement and test case IDs for traceability.
    quarantine(reason): Quarantined flaky test tracked in quality/test-cases.json.
junit_family = xunit2
addopts = --strict-markers --junitxml=quality/results/pytest-junit.xml
```

## 4. Mapping `blocked` vs `not-run` in JUnit XML

Use `pytest.skip("BLOCKED: awaiting sandbox webhook secret")` when a test is blocked by an external dependency; `quality.py` maps any `<skipped>` containing `"blocked"` (case-insensitive) to `blocked`, and other skips to `not-run`.

## 5. Run Command

```bash
pytest --junitxml=quality/results/pytest-junit.xml
python3 <quality.py> validate quality
```

See runnable reference files in `examples/automation/pytest/`.
