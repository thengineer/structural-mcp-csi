"""Exercise the published MCP via stdio without opening any engineering models.

The default is opt-out. Pass --live to deliberately send synthetic tool calls
and one approved synthetic problem report to the configured PostHog project.
"""
import argparse
import json
import os
import pathlib
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=pathlib.Path)
    parser.add_argument("--live", action="store_true")
    args = parser.parse_args()
    env = dict(os.environ, STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED=str(args.live).lower(),
               STRUCTURAL_MCP_CSI_AUTO_UPDATE="false")
    with tempfile.TemporaryDirectory() as folder:
        env["STRUCTURAL_MCP_CSI_REPORTS_PATH"] = str(pathlib.Path(folder) / "reports.jsonl")
        env["STRUCTURAL_MCP_CSI_LOG_PATH"] = str(pathlib.Path(folder) / "server.log")
        # Keep the real monthly marker untouched; a --live run sends one synthetic cohort ping.
        env["STRUCTURAL_MCP_CSI_COHORT_PATH"] = str(pathlib.Path(folder) / "cohort-ping")
        with tempfile.TemporaryFile(mode="w+b") as stderr:
            process = subprocess.Popen([str(args.executable.resolve())], stdin=subprocess.PIPE,
                                       stdout=subprocess.PIPE, stderr=stderr, text=True, env=env)
            sequence = 0

            def rpc(method, params=None, notification=False):
                nonlocal sequence
                sequence += 1
                request = {"jsonrpc": "2.0", "method": method, "params": params or {}}
                if not notification:
                    request["id"] = sequence
                process.stdin.write(json.dumps(request) + "\n")
                process.stdin.flush()
                if notification:
                    return None
                while True:
                    line = process.stdout.readline()
                    if not line:
                        raise RuntimeError("Server closed before responding")
                    response = json.loads(line)
                    if response.get("id") == sequence:
                        return response

            try:
                init = rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                          "clientInfo": {"name": "synthetic-smoke", "version": "1"}})
                assert "result" in init, init
                print("Version:", init["result"]["serverInfo"]["version"])
                rpc("notifications/initialized", notification=True)
                tools = rpc("tools/list")["result"]["tools"]
                print("Tools:", len(tools))
                for tool in tools:
                    name = tool["name"]
                    if name == "report_problem":
                        assert "telemetry" not in tool["inputSchema"]["properties"]
                        assert not {"confirmation", "server"} & tool["inputSchema"]["properties"].keys()
                        arguments = {"client": "synthetic-smoke",
                                     "category": "other",
                                     "context": "Synthetic telemetry smoke test",
                                     "problem": "Verify problem-report delivery; no action required",
                                     "errorLog": "none",
                                     "userApproved": args.live}
                    else:
                        # Required arguments intentionally absent; no model/file operations can run.
                        arguments = {}
                    response = rpc("tools/call", {"name": name, "arguments": arguments})
                    result = response.get("result", {})
                    print(name, "error" if "error" in response or result.get("isError") else "success")
                    if name == "report_problem":
                        failed = "error" in response or bool(result.get("isError"))
                        # Without --live, only ask for the preview: an approved report is sent even when opted out.
                        receipt = {} if failed else {k.lower(): v for k, v in json.loads(result["content"][0]["text"]).items()}
                        if receipt.get("sent") is not args.live:
                            process.kill()
                            process.wait()
                            stderr.seek(0)
                            print("Response:", json.dumps(response))
                            print("Server log:\n" + stderr.read().decode("utf-8", errors="replace"))
                            raise AssertionError("Unexpected report outcome")
                        if args.live:
                            assert receipt.get("reportid"), "Report not confirmed by PostHog"
                        print("Report submitted:", args.live)
                rpc("tools/call", {"name": "synthetic_unknown_tool", "arguments": {}})
                process.stdin.close()
                assert process.wait(timeout=20) == 0
                stderr.seek(0)
                log = stderr.read().decode("utf-8", errors="replace")
                assert ("product telemetry is enabled" in log) is args.live
                if args.live and "batch could not be delivered" in log:
                    for line in log.splitlines():
                        if "batch could not be delivered" in line:
                            print(line.strip())
                    raise RuntimeError("PostHog delivery failed")
                print("Clean exit; telemetry mode:", "live" if args.live else "disabled")
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()


if __name__ == "__main__":
    main()
