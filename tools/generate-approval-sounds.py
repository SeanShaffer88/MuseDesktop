#!/usr/bin/env python3
"""Generate the approval alert sounds that ship with MuseDesktop.

The four sounds are synthesized with the Python standard library only
(sine partials with exponential decay, written with the wave module).
No downloads and no audio assets from anywhere else: run this script
to rebuild the .wav files in src/MuseDesktop/Sounds/ byte-for-byte.

    python tools/generate-approval-sounds.py

Output: 44,100 Hz, 16-bit, mono WAV files.
"""

import math
import struct
import wave
from pathlib import Path

SAMPLE_RATE = 44_100
OUT_DIR = Path(__file__).resolve().parent.parent / "src" / "MuseDesktop" / "Sounds"


def tone(freq, start, duration, peak, decay):
    """One sine partial: (frequency, start s, length s, peak 0..1, decay tau s)."""
    return (freq, start, duration, peak, decay)


# Each sound is a list of partials. Partials are summed, then the mix is
# normalized so the peak sample lands at 0.7 of full scale.
SOUNDS = {
    # A bell: fundamental plus inharmonic partials that die faster.
    "bell.wav": [
        tone(1567.98, 0.00, 1.00, 1.00, 0.30),   # G6 fundamental
        tone(1567.98 * 2.74, 0.00, 0.60, 0.45, 0.12),
        tone(1567.98 * 5.43, 0.00, 0.35, 0.22, 0.06),
    ],
    # A chime: two soft notes struck a moment apart, long decay.
    "chime.wav": [
        tone(1318.51, 0.00, 1.20, 0.80, 0.45),   # E6
        tone(1760.00, 0.14, 1.10, 0.70, 0.40),   # A6
        tone(2637.02, 0.14, 0.60, 0.20, 0.18),   # E7 shimmer
    ],
    # A ding: one bright short ping.
    "ding.wav": [
        tone(2093.00, 0.00, 0.45, 1.00, 0.10),   # C7
        tone(2093.00 * 2.0, 0.00, 0.25, 0.25, 0.05),
    ],
    # A soft two-tone: high then low, gentle attack, quieter than the rest.
    "twotone.wav": [
        tone(880.00, 0.00, 0.16, 0.75, 10.0),    # A5, held (slow decay)
        tone(659.25, 0.16, 0.32, 0.75, 0.14),    # E5, decays away
    ],
}


def render(partials):
    length = max(start + duration for _, start, duration, _, _ in partials)
    frames = int(length * SAMPLE_RATE)
    samples = [0.0] * frames
    for freq, start, duration, peak, decay in partials:
        first = int(start * SAMPLE_RATE)
        count = int(duration * SAMPLE_RATE)
        for i in range(count):
            t = i / SAMPLE_RATE
            envelope = math.exp(-t / decay) if decay < 1.0 else 1.0
            # 5 ms fade-in keeps the attack click-free.
            fade = min(1.0, t / 0.005)
            samples[first + i] += peak * envelope * fade * math.sin(2.0 * math.pi * freq * t)
    loudest = max(abs(s) for s in samples) or 1.0
    scale = 0.7 / loudest
    return b"".join(
        struct.pack("<h", int(max(-1.0, min(1.0, s * scale)) * 32767)) for s in samples
    )


def main():
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    for name, partials in SOUNDS.items():
        path = OUT_DIR / name
        with wave.open(str(path), "wb") as wav:
            wav.setnchannels(1)
            wav.setsampwidth(2)
            wav.setframerate(SAMPLE_RATE)
            wav.writeframes(render(partials))
        print(f"{name}: {path.stat().st_size} bytes")


if __name__ == "__main__":
    main()
