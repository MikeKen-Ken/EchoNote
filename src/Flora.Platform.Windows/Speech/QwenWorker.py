"""EchoNote private worker. Stdin carries 16 kHz mono float32 buffers and bounded glossary context, never file paths."""
import base64
import json
import os
import sys
import warnings

# Redirect OS-level fd=1 to stderr so native C/CUDA/MKL writes cannot corrupt the JSON protocol stream.
_protocol_fd = os.dup(1)
os.dup2(2, 1)
protocol = os.fdopen(_protocol_fd, "w", encoding="utf-8", buffering=1)
sys.stdout = sys.stderr
warnings.filterwarnings("ignore")


def send(**data):
    print(json.dumps(data, ensure_ascii=True), file=protocol, flush=True)


def normalize_context(raw):
    if not isinstance(raw, str) or not raw:
        return ""
    cleaned = "".join(" " if ord(c) < 32 else c for c in raw).strip()
    return cleaned[:600]


def normalize_language(raw):
    if not isinstance(raw, str):
        return None
    lang = raw.strip()
    if not lang or lang.lower() == "auto":
        return None
    return lang


def decode_audio(np, encoded):
    audio = np.frombuffer(base64.b64decode(encoded, validate=True), dtype="<f4").copy()
    np.clip(audio, -1.0, 1.0, out=audio)
    return audio


def is_oom_error(torch, err):
    if hasattr(torch.cuda, "OutOfMemoryError") and isinstance(err, torch.cuda.OutOfMemoryError):
        return True
    name = type(err).__name__
    msg = str(err).lower()
    return "OutOfMemory" in name or "out of memory" in msg


def transcribe_batch(torch, model, audios, language, context, initial_batch_size):
    if not audios:
        return []
    results = [None] * len(audios)
    order = sorted(range(len(audios)), key=lambda idx: len(audios[idx]))
    pos = 0
    cur_bs = max(1, min(16, int(initial_batch_size)))
    while pos < len(order):
        take = min(cur_bs, len(order) - pos)
        batch_indices = order[pos:pos + take]
        batch_inputs = [(audios[idx], 16000) for idx in batch_indices]
        try:
            with torch.inference_mode():
                arg = batch_inputs[0] if len(batch_inputs) == 1 else batch_inputs
                outs = model.transcribe(audio=arg, language=language, context=context)
            if len(outs) != len(batch_indices):
                raise RuntimeError("batch size mismatch")
            for idx, item in zip(batch_indices, outs):
                results[idx] = {
                    "text": (item.text or "").strip(),
                    "language": item.language or "",
                }
            pos += take
        except Exception as err:
            if is_oom_error(torch, err) and take > 1:
                try:
                    torch.cuda.empty_cache()
                except Exception:
                    pass
                cur_bs = max(1, take // 2)
                continue
            raise
    return results


def main():
    import torch
    import numpy as np

    if not torch.cuda.is_available() or not torch.cuda.is_bf16_supported():
        send(error="cuda")
        return
    if torch.cuda.mem_get_info(0)[0] < 5 * 1024**3:
        send(error="memory")
        return
    from qwen_asr import Qwen3ASRModel

    torch.backends.cuda.matmul.allow_tf32 = True
    torch.backends.cudnn.allow_tf32 = True
    model = Qwen3ASRModel.from_pretrained(
        sys.argv[1], local_files_only=True, use_safetensors=True, dtype=torch.bfloat16, device_map="cuda:0",
        max_new_tokens=512, attn_implementation="sdpa",
    )
    if any(p.device.type != "cuda" for p in model.model.parameters()):
        send(error="cuda")
        return
    send(ready=True)
    for line in sys.stdin:
        request = json.loads(line)
        context = normalize_context(request.get("context", ""))
        language = normalize_language(request.get("language"))
        if "audios" in request:
            encoded_list = request["audios"]
            if not isinstance(encoded_list, list):
                send(error="failed")
                return
            audios = [decode_audio(np, enc) for enc in encoded_list]
            batch_size = request.get("batch_size", 12)
            if not isinstance(batch_size, int) or isinstance(batch_size, bool):
                batch_size = 12
            items = transcribe_batch(torch, model, audios, language, context, batch_size)
            send(id=request["id"], items=items)
        else:
            audio = decode_audio(np, request["audio"])
            with torch.inference_mode():
                item = model.transcribe(audio=(audio, 16000), language=language, context=context)[0]
            send(id=request["id"], text=(item.text or "").strip(), language=item.language or "")


try:
    main()
except Exception as problem:
    # Never forward paths, prompts, audio or library exceptions to the parent.
    msg = str(problem).lower()
    send(error="memory" if ("OutOfMemory" in type(problem).__name__ or "out of memory" in msg) else "failed")
