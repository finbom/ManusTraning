"""Speech worker for ManusReader: keeps the Swedish Kokoro model in memory.

Reads one JSON request per line on stdin: {"text", "voice", "speed"}.
Answers on stdout with one JSON line, {"bytes": n} or {"error": "..."}, followed
by n bytes of 24 kHz 16-bit mono PCM. Exits when stdin closes, so it never
outlives ManusReader.
"""
import json
import os
import re
import sys
import types
from pathlib import Path

# Keep the real stdout for the protocol; anything a library prints goes to stderr.
out = os.fdopen(os.dup(1), "wb")
os.dup2(2, 1)

# "repo=folder" for each model repo
MODELS = {repo: Path(folder) for repo, folder in (a.split("=", 1) for a in sys.argv[1:])}
MAX_TOKENS = 400  # the model takes at most 510


def reply(header, body=b""):
    out.write(json.dumps(header).encode("ascii") + b"\n" + body)
    out.flush()


def load():
    # All model files are already downloaded at pinned revisions: serve them from
    # disk instead of letting the libraries contact Hugging Face.
    import huggingface_hub

    def local_file(repo_id, filename, **_):
        path = MODELS[repo_id.split("/")[-1]] / filename
        if not path.is_file():
            raise FileNotFoundError(path)
        return str(path)

    huggingface_hub.hf_hub_download = local_file

    # Only load plain weights: a model file must never be able to run code.
    import torch
    torch_load = torch.load
    torch.load = lambda *args, **kw: torch_load(*args, **{**kw, "weights_only": True})

    # kokoro imports misaki (English pronunciation) at start, but Swedish never uses it.
    misaki = types.ModuleType("misaki")
    for name in ("en", "espeak"):
        sub = types.ModuleType("misaki." + name)
        sub.__getattr__ = lambda attr: type(attr, (), {}) if not attr.startswith("__") else _missing(attr)
        setattr(misaki, name, sub)
        sys.modules["misaki." + name] = sub
    sys.modules["misaki"] = misaki

    from kokoro_sv import SwedishKokoro
    return SwedishKokoro(device="cpu")


def _missing(attr):
    raise AttributeError(attr)


def token_count(tts, text):
    return sum(p in tts.model.vocab for p in tts.g2p(text).replace("ʏ", "y"))


def split(tts, text):
    """Splits text that is too long for the model, at the best break near the middle."""
    if token_count(tts, text) <= MAX_TOKENS:
        return [text]
    middle = len(text) / 2
    for pattern in (r"(?<=[.!?…])\s+", r"(?<=[,;:–])\s+", r"\s+"):
        breaks = [m for m in re.finditer(pattern, text) if len(text) * .2 < m.start() < len(text) * .8]
        if breaks:
            b = min(breaks, key=lambda m: abs(m.start() - middle))
            return split(tts, text[:b.start()]) + split(tts, text[b.end():])
    half = len(text) // 2
    return split(tts, text[:half]) + split(tts, text[half:])


def render(tts, request):
    import numpy as np
    text = " ".join(request["text"].split())
    if not any(c.isalnum() for c in text):
        return b""
    parts = [tts.synthesize(t, voice=request["voice"], speed=request["speed"])
             for t in split(tts, text) if token_count(tts, t) > 0]
    if not parts:
        return b""
    return (np.clip(np.concatenate(parts), -1, 1) * 32767).astype("<i2").tobytes()


def main():
    try:
        tts = load()
    except Exception as e:  # reported to the user by ManusReader
        reply({"error": f"{type(e).__name__}: {e}"})
        return 1
    reply({"bytes": 0})

    for line in sys.stdin.buffer:
        try:
            pcm = render(tts, json.loads(line))
        except Exception as e:
            reply({"error": f"{type(e).__name__}: {e}"})
        else:
            reply({"bytes": len(pcm)}, pcm)
    return 0


sys.exit(main())
