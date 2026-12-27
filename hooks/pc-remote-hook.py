import json
import os
import sys
import urllib.request


def read_hook_secret():
    local_app = os.environ.get("LOCALAPPDATA") or ""
    if not local_app:
        return ""
    path = os.path.join(local_app, "PcRemote", "hook_secret")
    try:
        with open(path, "r", encoding="utf-8") as f:
            return f.read().strip()
    except OSError:
        return ""


def get_project_name(payload):
    ws = payload.get("workspacePaths") or []
    if ws and isinstance(ws, list) and ws[0]:
        return os.path.basename(str(ws[0]).rstrip("\\/")) or "Antigravity"
    cwd = payload.get("cwd") or ""
    if cwd:
        return os.path.basename(str(cwd).rstrip("\\/")) or "Antigravity"
    return "Antigravity"


def read_last_assistant_snippet(transcript_path):
    if not transcript_path or not os.path.isfile(transcript_path):
        return ""
    try:
        size = os.path.getsize(transcript_path)
        read_len = min(size, 24576)
        with open(transcript_path, "rb") as f:
            f.seek(max(0, size - read_len))
            chunk = f.read().decode("utf-8", errors="ignore")
        lines = [ln.strip() for ln in chunk.splitlines() if ln.strip()]
        for ln in reversed(lines):
            try:
                obj = json.loads(ln)
            except ValueError:
                continue
            role = str(obj.get("role") or obj.get("type") or "").lower()
            if "assistant" in role or "model" in role:
                txt = obj.get("text") or obj.get("content") or ""
                if isinstance(txt, list):
                    parts = [p.get("text", "") for p in txt if isinstance(p, dict)]
                    txt = " ".join(p for p in parts if p)
                txt = str(txt).strip().replace("\n", " ")
                if txt:
                    return txt[:180]
    except OSError:
        pass
    return ""


def post_hook(payload, timeout):
    secret = read_hook_secret()
    if not secret:
        return None
    try:
        port = int(os.environ.get("PCREMOTE_HOOK_PORT", "8765"))
    except ValueError:
        port = 8765

    url = f"http://127.0.0.1:{port}/hook"
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(
        url,
        data=data,
        method="POST",
        headers={
            "Content-Type": "application/json; charset=utf-8",
            "X-Hook-Secret": secret,
        },
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            if resp.status == 200:
                raw = resp.read().decode("utf-8", errors="ignore").strip()
                return raw or "{}"
    except Exception:
        return None
    return None


def main():
    try:
        raw_in = sys.stdin.read()
        data = json.loads(raw_in) if raw_in.strip() else {}
    except Exception:
        print("{}")
        return

    event_name = str(data.get("hookEventName") or "")
    project = get_project_name(data)
    last_prompt = str(data.get("lastUserInput") or "")[:160]

    if event_name == "Stop":
        summary = read_last_assistant_snippet(data.get("transcriptPath"))
        post_hook(
            {
                "event": "stop",
                "project": project,
                "reason": str(data.get("terminationReason") or ""),
                "error": str(data.get("error") or "")[:200],
                "summary": summary,
                "prompt": last_prompt,
            },
            timeout=2.5,
        )
        print("{}")
        return

    if event_name == "PreToolUse":
        tc = data.get("toolCall") or {}
        tool_name = str(tc.get("name") or "")
        args = tc.get("args") or {}

        if tool_name == "run_command":
            cmd = str(args.get("CommandLine") or "")[:500]
            summary = str(args.get("toolSummary") or "Komut calistirma")[:120]
            resp = post_hook(
                {
                    "event": "approval",
                    "project": project,
                    "title": "Komut Onayi",
                    "summary": summary,
                    "body": cmd,
                    "prompt": last_prompt,
                },
                timeout=112,
            )
            if resp:
                try:
                    parsed = json.loads(resp)
                    if isinstance(parsed, dict) and parsed.get("decision") in ("allow", "deny", "ask", "force_ask"):
                        print(json.dumps(parsed, ensure_ascii=False))
                        return
                except ValueError:
                    pass
            print('{"decision":"ask"}')
            return

        if tool_name == "ask_question":
            questions = args.get("questions") or []
            q_text = "Soru"
            options = []
            if isinstance(questions, list) and questions and isinstance(questions[0], dict):
                q_obj = questions[0]
                q_text = str(q_obj.get("question") or "Soru")[:300]
                raw_opts = q_obj.get("options") or []
                if isinstance(raw_opts, list):
                    options = [str(o)[:120] for o in raw_opts[:10] if str(o).strip()]
            resp = post_hook(
                {
                    "event": "question",
                    "project": project,
                    "title": "Antigravity Sorusu",
                    "summary": q_text,
                    "body": q_text,
                    "options": options,
                    "prompt": last_prompt,
                },
                timeout=112,
            )
            if resp:
                try:
                    parsed = json.loads(resp)
                    if isinstance(parsed, dict) and parsed.get("decision") in ("allow", "deny", "ask", "force_ask"):
                        print(json.dumps(parsed, ensure_ascii=False))
                        return
                except ValueError:
                    pass
            print('{"decision":"ask"}')
            return

    print("{}")


if __name__ == "__main__":
    main()
