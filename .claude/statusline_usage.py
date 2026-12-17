# Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
r"""Строка состояния Project Barotrauma [Claude, 07.12; перенесена из Solarito]: показывает расход лимита (5 ч и 7 дней) и пишет его в файл для сессий.

Claude Code передаёт на вход JSON с rate_limits.five_hour / seven_day (used_percentage, resets_at). Сессия сама счётчик
не видит — читает T:/claude_scratch/usage.json (последнее) и usage_log.tsv (время, 5ч %, 7д % — при смене значения),
чтобы считать расход за день (правило владельца 29.11: за день больше 94 % недельного — стоп и итог).
"""
import json
import os
import sys
import time

OUT = "T:/claude_scratch/usage.json"
LOG = "T:/claude_scratch/usage_log.tsv"


def pct(block):
    try:
        return round(float(block.get("used_percentage")), 1)
    except (AttributeError, TypeError, ValueError):
        return None


def main():
    try:
        data = json.loads(sys.stdin.read() or "{}")
    except ValueError:
        data = {}
    rl = data.get("rate_limits") or {}
    five, week = pct(rl.get("five_hour") or {}), pct(rl.get("seven_day") or {})
    now = time.strftime("%Y-%m-%d %H:%M:%S")
    if five is not None or week is not None:
        rec = {"t": now, "five_hour": five, "seven_day": week,
               "five_hour_resets": (rl.get("five_hour") or {}).get("resets_at"),
               "seven_day_resets": (rl.get("seven_day") or {}).get("resets_at")}
        try:
            tmp = OUT + ".tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(rec, f, ensure_ascii=False)
            os.replace(tmp, OUT)
            last = ""
            if os.path.exists(LOG):
                with open(LOG, "rb") as f:
                    f.seek(max(0, os.path.getsize(LOG) - 200))
                    tail = f.read().decode("utf-8", "ignore").strip().splitlines()
                    last = tail[-1].split("\t", 1)[1] if tail and "\t" in tail[-1] else ""
            line = f"{five}\t{week}\t{str(data.get('session_id', '?'))[:8]}"
            if line != last:
                with open(LOG, "a", encoding="utf-8") as f:
                    f.write(f"{now}\t{line}\n")
        except OSError:
            pass
    parts = []
    if five is not None:
        parts.append(f"5h {five:.0f}%")
    if week is not None:
        parts.append(f"7d {week:.0f}%")
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stdout.write(" | ".join(parts) if parts else "лимит: нет данных")


if __name__ == "__main__":
    main()
