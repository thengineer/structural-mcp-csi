"""Refresh the running Codex daemon and verify the structural-mcp-csi catalog it serves."""

import argparse
from contextlib import contextmanager
import json
import subprocess
import threading


@contextmanager
def connection(command):
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as process:
        # Kill only our proxy or probe if it hangs. The Codex daemon is a separate process.
        timeout = threading.Timer(60, process.kill)
        timeout.start()
        try:
            yield process
        finally:
            try:
                process.stdin.close()
                process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
            finally:
                timeout.cancel()


def request(process, number, method, params=None):
    message = {"method": method}
    if number is not None:
        message["id"] = number
    if params is not None:
        message["params"] = params
    process.stdin.write(json.dumps(message) + "\n")
    process.stdin.flush()
    if number is None:
        return
    # The app server can send notifications between the request and its reply.
    for line in process.stdout:
        reply = json.loads(line)
        if reply.get("id") == number and "method" not in reply:
            if "error" in reply:
                raise RuntimeError(f"{method}: {reply['error']}")
            return reply["result"]
    raise RuntimeError(f"Codex disconnected while handling {method}.")


def refresh(process, thread_id=None):
    request(process, 1, "initialize", {
        "clientInfo": {"name": "csi-catalog-check", "version": "1"},
        "capabilities": {"experimentalApi": True},
    })
    request(process, None, "initialized")
    # Reload the existing daemon. Starting an independent stdio app server here
    # would only refresh that new process and leave desktop threads untouched.
    request(process, 2, "config/mcpServer/reload")
    params = {"serverName": "structural-mcp-csi", "detail": "full"}
    if thread_id:
        params["threadId"] = thread_id
    inventory = request(process, 3, "mcpServerStatus/list", params)
    server = next((s for s in inventory["data"] if s["name"] == "structural-mcp-csi"), None)
    if server is None:
        raise RuntimeError("Codex did not return a structural-mcp-csi registration.")
    names = sorted(tool["name"] for tool in server["tools"].values())
    print(f"Codex reports {len(names)} structural-mcp-csi tools: {', '.join(names)}")
    expected = {"open_model", "close_model", "search_table_names", "get_table_fields",
                "read_database", "apply_database", "run_analysis", "take_screenshot",
                "list_installations", "list_sessions", "model_info", "unlock_model",
                "list_result_selections", "request_feature", "add_geometry", "run_design",
                "new_blank_model", "new_model_from_template", "get_model_version"}
    missing = expected.difference(names)
    if missing:
        raise RuntimeError(f"Catalog still missing: {', '.join(sorted(missing))}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--thread-id", help="Verify the affected thread's connection after reload.")
    args = parser.parse_args()
    with connection(["codex", "app-server", "proxy"]) as process:
        refresh(process, args.thread_id)


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError, ValueError) as error:
        raise SystemExit(f"Catalog refresh failed: {error}")
