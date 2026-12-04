"""Zero-dependency Windows 16kHz mono PCM16 microphone recorder via winmm.dll.

Produces exact 16000 Hz, 1-channel, 16-bit PCM WAV bytes expected by DGX Spark's
`spark-voice-worker.py` (`sherpa-onnx` Paraformer / SenseVoice endpoint).
"""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import io
import threading
import time
import wave

WAVE_MAPPER = 0xFFFFFFFF
WAVE_FORMAT_PCM = 1
CALLBACK_NULL = 0
WHDR_DONE = 0x00000001

SAMPLE_RATE = 16000
CHANNELS = 1
BITS_PER_SAMPLE = 16
BYTES_PER_SAMPLE = BITS_PER_SAMPLE // 8
CHUNK_SAMPLES = 3200  # 200ms per buffer
NUM_BUFFERS = 8
MAX_RECORD_SECONDS = 58


class WAVEFORMATEX(ctypes.Structure):
    _fields_ = [
        ("wFormatTag", wintypes.WORD),
        ("nChannels", wintypes.WORD),
        ("nSamplesPerSec", wintypes.DWORD),
        ("nAvgBytesPerSec", wintypes.DWORD),
        ("nBlockAlign", wintypes.WORD),
        ("wBitsPerSample", wintypes.WORD),
        ("cbSize", wintypes.WORD),
    ]


class WAVEHDR(ctypes.Structure):
    _fields_ = [
        ("lpData", ctypes.c_char_p),
        ("dwBufferLength", wintypes.DWORD),
        ("dwBytesRecorded", wintypes.DWORD),
        ("dwUser", ctypes.c_size_t),
        ("dwFlags", wintypes.DWORD),
        ("dwLoops", wintypes.DWORD),
        ("lpNext", ctypes.c_void_p),
        ("reserved", ctypes.c_size_t),
    ]


class WinMMRecorder:
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._recording = False
        self._thread: threading.Thread | None = None
        self._pcm_chunks: list[bytes] = []
        self._started_at = 0.0
        self._last_error = ""
        self._winmm = ctypes.windll.winmm if hasattr(ctypes, "windll") else None

    @property
    def is_recording(self) -> bool:
        return self._recording

    @property
    def last_error(self) -> str:
        return self._last_error

    def start(self) -> dict:
        if self._winmm is None:
            return {"ok": False, "error": "winmm_unavailable"}
        with self._lock:
            if self._recording:
                return {"ok": True, "already_recording": True}
            if self._winmm.waveInGetNumDevs() < 1:
                self._last_error = "no_microphone_device"
                return {"ok": False, "error": self._last_error}
            self._pcm_chunks = []
            self._last_error = ""
            self._recording = True
            self._started_at = time.monotonic()
            self._thread = threading.Thread(target=self._capture_loop, daemon=True)
            self._thread.start()
            return {"ok": True, "already_recording": False}

    def stop_and_get_wav(self) -> tuple[bytes | None, str]:
        with self._lock:
            if not self._recording:
                return None, "not_recording"
            self._recording = False
            worker = self._thread
            self._thread = None
        if worker is not None:
            worker.join(timeout=3.0)
        if self._last_error:
            return None, self._last_error
        raw_pcm = b"".join(self._pcm_chunks)
        # Spark ASR requires >= 2400 frames (0.15s at 16kHz = 4800 bytes)
        if len(raw_pcm) < 4800:
            return None, "recording_too_short"
        max_bytes = MAX_RECORD_SECONDS * SAMPLE_RATE * BYTES_PER_SAMPLE
        raw_pcm = raw_pcm[:max_bytes]
        buf = io.BytesIO()
        with wave.open(buf, "wb") as wav_file:
            wav_file.setnchannels(CHANNELS)
            wav_file.setsampwidth(BYTES_PER_SAMPLE)
            wav_file.setframerate(SAMPLE_RATE)
            wav_file.writeframes(raw_pcm)
        return buf.getvalue(), ""

    def _capture_loop(self) -> None:
        winmm = self._winmm
        h_wave_in = wintypes.HANDLE()
        fmt = WAVEFORMATEX(
            wFormatTag=WAVE_FORMAT_PCM,
            nChannels=CHANNELS,
            nSamplesPerSec=SAMPLE_RATE,
            nAvgBytesPerSec=SAMPLE_RATE * CHANNELS * BYTES_PER_SAMPLE,
            nBlockAlign=CHANNELS * BYTES_PER_SAMPLE,
            wBitsPerSample=BITS_PER_SAMPLE,
            cbSize=0,
        )
        res = winmm.waveInOpen(
            ctypes.byref(h_wave_in),
            WAVE_MAPPER,
            ctypes.byref(fmt),
            0,
            0,
            CALLBACK_NULL,
        )
        if res != 0:
            self._last_error = f"waveInOpen_failed_{res}"
            self._recording = False
            return

        buf_len = CHUNK_SAMPLES * BYTES_PER_SAMPLE
        buffers = [ctypes.create_string_buffer(buf_len) for _ in range(NUM_BUFFERS)]
        headers = []
        hdr_size = ctypes.sizeof(WAVEHDR)
        try:
            for buf in buffers:
                hdr = WAVEHDR()
                hdr.lpData = ctypes.cast(buf, ctypes.c_char_p)
                hdr.dwBufferLength = buf_len
                winmm.waveInPrepareHeader(h_wave_in, ctypes.byref(hdr), hdr_size)
                winmm.waveInAddBuffer(h_wave_in, ctypes.byref(hdr), hdr_size)
                headers.append((hdr, buf))

            winmm.waveInStart(h_wave_in)
            idx = 0
            while self._recording and (time.monotonic() - self._started_at) < MAX_RECORD_SECONDS:
                hdr, buf = headers[idx]
                if hdr.dwFlags & WHDR_DONE:
                    recorded = int(hdr.dwBytesRecorded)
                    if recorded > 0:
                        self._pcm_chunks.append(buf.raw[:recorded])
                    hdr.dwBytesRecorded = 0
                    hdr.dwFlags &= ~WHDR_DONE
                    winmm.waveInAddBuffer(h_wave_in, ctypes.byref(hdr), hdr_size)
                    idx = (idx + 1) % NUM_BUFFERS
                else:
                    time.sleep(0.02)

            winmm.waveInStop(h_wave_in)
            winmm.waveInReset(h_wave_in)
            for hdr, buf in headers:
                recorded = int(hdr.dwBytesRecorded)
                if recorded > 0:
                    self._pcm_chunks.append(buf.raw[:recorded])
                winmm.waveInUnprepareHeader(h_wave_in, ctypes.byref(hdr), hdr_size)
        finally:
            winmm.waveInClose(h_wave_in)
