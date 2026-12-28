"""How the measurement tools (eval_agent, eval_pipeline, eval_vision, stt_eval) write numbers, alike."""
from __future__ import annotations

import statistics


def pct(k: int, n: int) -> str:
    """7 of 9 -> "7/9 (78%)"; nothing to count -> "-"."""
    return f"{k}/{n} ({100 * k / n:.0f}%)" if n else "-"


def ms(values) -> str:
    """The median of some durations in ms: "<1 ms", "350 ms"; none -> "-"."""
    v = [x for x in values if x is not None]
    if not v:
        return "-"
    m = statistics.median(v)
    return f"{m:.0f} ms" if m >= 1 else "<1 ms"
