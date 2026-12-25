"""Compare metadata-only reads on Codex and ChatGPT IDs. No turn or title output."""
import json
import queue
import shutil
import subprocess
import sys
import threading
import uuid

def probe(codex, chat):
    exe = shutil.which("codex.exe")
    with subprocess.Popen([exe, "app-server", "--stdio"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW) as process:
        replies = queue.Queue()
        def receive():
            for line in process.stdout:
                replies.put(json.loads(line))
            replies.put(None)
        threading.Thread(target=receive, daemon=True).start()

        def request(method, params, seq=None):
            obj = dict(method=method, params=params)
            if seq is not None:
                obj["id"] = seq
            process.stdin.write((json.dumps(obj) + "\n").encode())
            process.stdin.flush()
            while seq is not None:
                response = replies.get(timeout=12)
                if response is None:
                    raise RuntimeError("app-server exited")
                if response.get("id") == seq and "method" not in response:
                    return response

        try:
            result = request("initialize", dict(clientInfo=dict(name="chatnav_probe", version="1.0"),
                                               capabilities=dict(experimentalApi=True)), 1)
            if "result" not in result:
                raise RuntimeError("initialization failed")
            request("initialized", {})
            for seq, (name, key) in enumerate([("Codex", codex), ("ChatGPT", chat)], 2):
                response = request("thread/read", dict(threadId=key, includeTurns=False), seq)
                error = response.get("error", {})
                print(name, "matched", response.get("result", {}).get("thread", {}).get("id") == key,
                      "code", error.get("code"), "detail", error.get("message", "").replace(key, "<id>")[:130])
            response = request("mcpServerStatus/list", dict(detail="toolsAndAuthOnly"), 4)
            data = response.get("result", {}).get("data", [])
            print("registrations", len(data), "error", response.get("error", {}).get("code"))
            for server in data:
                names = list(server.get("tools", {}))
                print("is codex_app", server.get("name") == "codex_app", "tool count", len(names),
                      "history tools", [t for t in names if "thread" in t or "conversation" in t][:12])
            scoped = request("mcpServerStatus/list", dict(serverName="codex_app", threadId=codex,
                             detail="toolsAndAuthOnly"), 5)
            print("scoped available", any("read_thread" in s.get("tools", {})
                  for s in scoped.get("result", {}).get("data", [])), "code", scoped.get("error", {}).get("code"))
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=4)
            except subprocess.TimeoutExpired:
                process.terminate()

if __name__ == "__main__":
    probe(*(str(uuid.UUID(x)) for x in sys.argv[1:]))
