"""Build the shared 16 kHz mono STT comparison set.

This is a PROXY corpus: the clean utterances are synthesized by the current
GPT-SoVITS voices (Firefly 9880, March 7th 9881) from known ground-truth text,
then copies are mixed with white/pink noise. A few real voice-actor reference
clips with known transcripts are added. It does not replace recordings of the
user's own voice; use record_stt_corpus.py for that.

Writes <out>/wav/*.wav and <out>/manifest.jsonl ({id, wav, text, voice, kind, keywords}).
"""

from __future__ import annotations

import argparse
import json
import urllib.request
import wave
import zlib
from io import BytesIO
from pathlib import Path

import numpy as np
from scipy.signal import resample_poly

PROJECT_ROOT = Path(__file__).resolve().parents[2]

LINES = [
    ("name1", "流萤，今天晚上我们一起去看烟花吧。", ["流萤"]),
    ("name2", "三月七你又在偷偷拍照了吗？", ["三月七"]),
    ("name3", "帮我问问三月七和流萤，谁更喜欢吃甜食。", ["三月七", "流萤"]),
    ("game1", "开拓者在匹诺康尼的梦境里迷路了。", ["开拓者", "匹诺康尼"]),
    ("game2", "这次抽卡又歪了，九十抽才出金。", ["抽卡", "出金"]),
    ("game3", "先把遗器刷满，再去打模拟宇宙。", ["遗器", "模拟宇宙"]),
    ("game4", "小心苦力怕，它马上就要爆炸了！", ["苦力怕"]),
    ("game5", "我们需要黑曜石和打火石来点燃下界传送门。", ["黑曜石", "打火石", "下界传送门"]),
    ("mix1", "帮我打开 Minecraft 的 server 设置。", ["Minecraft", "server"]),
    ("mix2", "这个 bug 我已经在 GitHub 上提了 issue。", ["bug", "GitHub", "issue"]),
    ("mix3", "今天的 meeting 改到下午三点，记得带上 laptop。", ["meeting", "laptop"]),
    ("short1", "好的。", []),
    ("short2", "停一下。", []),
    ("short3", "等等！", []),
    ("long1", "如果明天天气不错的话，我想先去图书馆把没看完的那本书还掉，然后顺路买点水果，下午再和你一起把 Minecraft 里的那座城堡盖完。", ["Minecraft"]),
    ("long2", "其实我一直在想，要是我们能把这个陪伴程序做得再聪明一点，比如能记住你上周说过的事情，聊天的时候应该会自然很多吧。", []),
]
NOISY_IDS = ["name1", "game4", "mix1", "long1"]

VOICES = {
    "firefly": ("http://127.0.0.1:9880", "firefly"),
    "march7": ("http://127.0.0.1:9881", "march7"),
}


def read_profile(character: str) -> dict[str, str]:
    path = PROJECT_ROOT / "config" / "characters" / character / "profile.yaml"
    values: dict[str, str] = {}
    for raw in path.read_text(encoding="utf-8").splitlines():
        if not raw or raw.lstrip().startswith("#") or raw[0].isspace() or ":" not in raw:
            continue
        key, value = raw.split(":", 1)
        values[key.strip()] = value.strip().strip('"').strip("'")
    return values


def read_wav(data: bytes) -> tuple[np.ndarray, int]:
    with wave.open(BytesIO(data), "rb") as w:
        rate, ch, width = w.getframerate(), w.getnchannels(), w.getsampwidth()
        frames = w.readframes(w.getnframes())
    assert width == 2
    x = np.frombuffer(frames, dtype="<i2").astype(np.float32) / 32768.0
    if ch > 1:
        x = x.reshape(-1, ch).mean(axis=1)
    return x, rate


def to_16k(x: np.ndarray, rate: int) -> np.ndarray:
    if rate == 16000:
        return x
    from math import gcd
    g = gcd(16000, rate)
    return resample_poly(x, 16000 // g, rate // g).astype(np.float32)


def write_wav(path: Path, x: np.ndarray) -> None:
    pcm = (np.clip(x, -1, 1) * 32767).astype("<i2").tobytes()
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(16000)
        w.writeframes(pcm)


def add_noise(x: np.ndarray, snr_db: float, kind: str, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    noise = rng.standard_normal(len(x)).astype(np.float32)
    if kind == "pink":
        spec = np.fft.rfft(noise)
        freqs = np.arange(len(spec))
        spec[1:] /= np.sqrt(freqs[1:])
        noise = np.fft.irfft(spec, n=len(x)).astype(np.float32)
    sig_p = float(np.mean(x ** 2)) or 1e-9
    noise *= np.sqrt(sig_p / (10 ** (snr_db / 10)) / float(np.mean(noise ** 2)))
    return x + noise


def synthesize(url: str, prof: dict[str, str], text: str) -> bytes:
    ref_free = prof.get("gpt_sovits_ref_free", "false").lower() == "true"
    payload = {
        "text": text, "text_lang": "zh",
        "ref_audio_path": str((PROJECT_ROOT / prof["gpt_sovits_ref_audio"]).resolve()),
        "prompt_text": "" if ref_free else prof["gpt_sovits_prompt_text"],
        "prompt_lang": prof.get("gpt_sovits_prompt_lang", "zh"),
        "text_split_method": "cut5", "batch_size": 1, "media_type": "wav",
        "streaming_mode": 0, "seed": 12345,
    }
    req = urllib.request.Request(url + "/tts", data=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
                                 headers={"Content-Type": "application/json"}, method="POST")
    with urllib.request.urlopen(req, timeout=300) as r:
        return r.read()


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--out", type=Path, default=PROJECT_ROOT / "artifacts" / "speech-p0" / "stt-corpus")
    p.add_argument("--voices", default="firefly,march7")
    args = p.parse_args()
    wav_dir = args.out / "wav"
    wav_dir.mkdir(parents=True, exist_ok=True)
    manifest = []

    for voice in args.voices.split(","):
        url, char = VOICES[voice]
        prof = read_profile(char)
        for lid, text, keywords in LINES:
            x, rate = read_wav(synthesize(url, prof, text))
            x = to_16k(x, rate)
            name = f"{voice}-{lid}"
            write_wav(wav_dir / f"{name}.wav", x)
            manifest.append({"id": name, "wav": f"wav/{name}.wav", "text": text, "voice": voice, "kind": "tts-clean", "keywords": keywords})
            print(name, round(len(x) / 16000, 2), flush=True)
            if voice == "firefly" and lid in NOISY_IDS:
                for kind, snr in (("white", 15.0), ("pink", 5.0)):
                    noisy = add_noise(x, snr, kind, seed=zlib.crc32(f"{lid}-{kind}".encode()))
                    nname = f"{name}-{kind}{int(snr)}db"
                    write_wav(wav_dir / f"{nname}.wav", noisy)
                    manifest.append({"id": nname, "wav": f"wav/{nname}.wav", "text": text, "voice": voice, "kind": f"tts-{kind}-{int(snr)}db", "keywords": keywords})

    real = [
        (".runtime/GPT-SoVITS/samples/sample_1.wav", "谢谢你，我们快去体验一下附近的游乐设施吧，目标就暂定为——用光所有代币！", "firefly-va"),
        (".runtime/GPT-SoVITS/samples/sample_2.wav", "从建成的那一刻起，大剧院便不断地为整个美梦世界奏响谐乐颂。", "firefly-va"),
    ]
    m7 = read_profile("march7")
    real.append((m7["gpt_sovits_ref_audio"], m7["gpt_sovits_prompt_text"], "march7-va"))
    for i, (rel, text, voice) in enumerate(real, 1):
        x, rate = read_wav((PROJECT_ROOT / rel).read_bytes())
        name = f"real-{voice}-{i}"
        write_wav(wav_dir / f"{name}.wav", to_16k(x, rate))
        manifest.append({"id": name, "wav": f"wav/{name}.wav", "text": text, "voice": voice, "kind": "voice-actor", "keywords": []})

    with (args.out / "manifest.jsonl").open("w", encoding="utf-8") as f:
        for row in manifest:
            f.write(json.dumps(row, ensure_ascii=False) + "\n")
    print(f"{len(manifest)} utterances -> {args.out}")


if __name__ == "__main__":
    main()
