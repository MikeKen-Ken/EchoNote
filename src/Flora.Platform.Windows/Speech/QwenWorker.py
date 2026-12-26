"""EchoNote private worker. Stdin carries 16 kHz mono float32 buffers, never file paths."""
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
        audio = np.frombuffer(base64.b64decode(request["audio"], validate=True), dtype="<f4").copy()
        np.clip(audio, -1.0, 1.0, out=audio)
        with torch.inference_mode():
            item = model.transcribe(audio=(audio, 16000), language=None, context="")[0]
        send(id=request["id"], text=(item.text or "").strip(), language=item.language or "")


try:
    main()
except Exception as problem:
    # Never forward paths, prompts, audio or library exceptions to the parent.
    send(error="memory" if "OutOfMemory" in type(problem).__name__ else "failed")
