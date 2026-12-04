import json
import time

from meter_mcp.service import Service


def wait_for_job(directory, operation_id):
    deadline = time.monotonic() + 3
    path = directory / f"op-{operation_id}.json"
    while time.monotonic() < deadline:
        job = json.loads(path.read_text(encoding="utf-8"))
        if job["status"] not in {"queued", "running"}:
            return job
        time.sleep(0.025)
    raise AssertionError("Job did not complete")


def test_async_wrapper_waits_for_actual_bridge_completion(tmp_path):
    class FakeBridge:
        state_dir = tmp_path
        polls = 0

        def operation(self, operation_id):
            self.polls += 1
            return {"operation_id": operation_id, "status": "running"} if self.polls == 1 else {"operation_id": operation_id, "status": "complete", "result": {"backup": "finished-path"}}

    service = Service(FakeBridge())
    operation = service.start_job(lambda: {"operation_id": "abc123", "status": "running"})
    job = wait_for_job(tmp_path, operation["operation_id"])
    assert job["status"] == "complete" and job["result"]["backup"] == "finished-path"
    assert job["bridge_operation_id"] == "abc123"
    service.pool.shutdown()


def test_async_unknown_is_not_reported_as_success(tmp_path):
    class FakeBridge:
        state_dir = tmp_path

        def operation(self, operation_id):
            return {"operation_id": operation_id, "status": "unknown"}

    service = Service(FakeBridge())
    operation = service.start_job(lambda: {"operation_id": "abc123", "status": "running"})
    job = wait_for_job(tmp_path, operation["operation_id"])
    assert job["status"] == "unknown" and job["bridge_operation_id"] == "abc123"
    service.pool.shutdown()
