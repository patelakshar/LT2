#!/usr/bin/env python3
"""
Lightweight Python PDF & OCR Consensus Worker for PdfSolverMvc.

Modes:
  1) Default native mode: PyMuPDF + pdfplumber
     - CropBox-accurate PDF word boxes, ruled vector tables, and mixed prose in reading order.
     - Keeps fast path zero-overhead (no heavyweight OCR model imports on clean digital PDFs).
  2) Capabilities probe (--capabilities):
     - Reports exact availability/readiness of all installed GitHub Python engines:
       PyMuPDF, pdfplumber, RapidOCR, Img2Table, OnnxTR (docTR), Surya OCR, and Chandra OCR.
  3) Scanned / Weak-Page OCR & Table Rescue (--ocr):
     - RapidOCR (bundled PP-OCRv3 ONNX weights, 100% offline CPU/ARM64)
     - Img2Table (OpenCV bordered + borderless image table reconstruction using RapidOCR word boxes)
     - OnnxTR / docTR (when local ONNX weights are cached in ~/.cache/onnxtr/models)
     - Surya OCR & Chandra OCR (auto-activated when llama-server / MLX / vLLM / local HF cache is ready)
"""

from __future__ import annotations

import importlib.util
import io
import json
import os
import re
import shutil
import sys
import time
import urllib.request
import warnings
from html.parser import HTMLParser

warnings.filterwarnings("ignore")

import pymupdf
import pdfplumber

IHS_NOISE_RE = re.compile(
    r"Provided\s+b[yi]?\s*IHS\s+under\s+license|"
    r"No\s+reproduction\s+or\s+networking\s+permitted|"
    r"^\s*i?Li+censee\s*=|"
    r"Not\s+for\s+Resale,\s*\d{2}/\d{2}/\d{4}|"
    r"Copyright\s+American\s+Petroleum\s+Institute|"
    r"ISO\s+13709:\d{4}\(E\)|"
    r"API\s+Standard\s+610\s*/\s*ISO\s+13709|"
    r"All\s+rights\s+reserved",
    re.IGNORECASE,
)
ASCII_DIVIDER_RE = re.compile(r"^[-,`'\s\"_]{8,}$")
WHITESPACE_RE = re.compile(r"\s+")


def clean_cell(val: str | None) -> str:
    if not val:
        return ""
    lines = [WHITESPACE_RE.sub(" ", ln).strip() for ln in str(val).splitlines()]
    lines = [ln for ln in lines if ln]
    return "\n".join(lines)


def is_noise_line(text: str, y0: float, y1: float, x0: float, x1: float, pw: float, ph: float) -> bool:
    t = text.strip()
    if not t:
        return True
    if ASCII_DIVIDER_RE.match(t):
        return True
    in_margin = (y0 <= ph * 0.075) or (y1 >= ph * 0.925) or (x1 <= pw * 0.11) or (x0 >= pw * 0.89)
    if IHS_NOISE_RE.search(t):
        return True
    if in_margin and re.match(r"^(?:\d{1,3}|[ivxlcdm]{1,5}|Copyright|Provided|Licensee.*|Institute)$", t, re.IGNORECASE):
        if "Copyright" in t or "Licensee" in t or "Institute" in t:
            return True
    return False


def to_pdf_word_box(fitz_page: pymupdf.Page, inv_mat: pymupdf.Matrix, x0: float, y0: float, x1: float, y1: float, text: str) -> dict:
    p1 = pymupdf.Point(x0, y1) * inv_mat
    p2 = pymupdf.Point(x1, y0) * inv_mat
    left = round(min(p1.x, p2.x), 2)
    right = round(max(p1.x, p2.x), 2)
    bottom = round(min(p1.y, p2.y), 2)
    top = round(max(p1.y, p2.y), 2)
    return {
        "left": left,
        "right": right,
        "bottom": bottom,
        "top": top,
        "text": text,
    }


def _tokenize_words_to_tokens(words: list[str]) -> list[str]:
    tokens = []
    for wtxt in words:
        for part in re.split(r"[^\w.\-/#]+", wtxt):
            pt = part.strip(".,;:")
            if pt:
                tokens.append(pt)
    return tokens


def extract_page(fitz_doc: pymupdf.Document, plumber_doc: pdfplumber.PDF | None, page_num_1: int) -> dict:
    fpage = fitz_doc.load_page(page_num_1 - 1)
    rect = fpage.rect
    pw, ph = float(rect.width), float(rect.height)
    inv_mat = ~fpage.transformation_matrix

    # 1. Word extraction in clean top-down reading order mapped back to exact PDF coordinates
    raw_words = fpage.get_text("words", sort=True) or []
    words_out = []
    tokens = []
    for w in raw_words:
        wx0, wy0, wx1, wy1, wtxt = float(w[0]), float(w[1]), float(w[2]), float(w[3]), str(w[4]).strip()
        if not wtxt or ASCII_DIVIDER_RE.match(wtxt) or IHS_NOISE_RE.search(wtxt):
            continue
        words_out.append(to_pdf_word_box(fpage, inv_mat, wx0, wy0, wx1, wy1, wtxt))
        for part in re.split(r"[^\w.\-/#]+", wtxt):
            pt = part.strip(".,;:")
            if pt:
                tokens.append(pt)

    # 2. Detect explicit vector-ruled tables via pdfplumber and merge cleanly with surrounding PyMuPDF prose lines
    table_entries = []
    has_ruled_tables = False
    if plumber_doc is not None and 0 <= (page_num_1 - 1) < len(plumber_doc.pages):
        ppage = plumber_doc.pages[page_num_1 - 1]
        try:
            found_tables = ppage.find_tables(table_settings={
                "vertical_strategy": "lines",
                "horizontal_strategy": "lines",
                "snap_tolerance": 4,
                "join_tolerance": 4,
            }) or []
        except Exception:
            found_tables = []

        for tbl in found_tables:
            bbox = tbl.bbox  # (x0, top, x1, bottom)
            if not bbox:
                continue
            rows_raw = tbl.extract() or []
            clean_rows = []
            for r in rows_raw:
                cleaned = [clean_cell(c) for c in r]
                if any(cleaned):
                    clean_rows.append(cleaned)
            # Require genuine table with >= 2 columns & >= 2 rows (avoid drawing frame false positives)
            if len(clean_rows) >= 2 and max((len(r) for r in clean_rows), default=0) >= 2:
                # Filter out giant single-paragraph cells inside drawing frames
                if any(len(c) > 420 for r in clean_rows for c in r) and len(clean_rows) <= 3:
                    continue
                has_ruled_tables = True
                table_entries.append({
                    "top": float(bbox[1]),
                    "bottom": float(bbox[3]),
                    "left": float(bbox[0]),
                    "right": float(bbox[2]),
                    "rows": clean_rows,
                })

    # 3. Extract PyMuPDF text lines outside any detected ruled tables so mixed pages keep prose + tables in exact Y order
    text_dict = fpage.get_text("dict", sort=True) or {}
    raw_prose_lines = []
    for block in text_dict.get("blocks", []):
        if block.get("type", 0) != 0:
            continue
        for line in block.get("lines", []):
            lbox = line.get("bbox", (0, 0, 0, 0))
            lx0, ly0, lx1, ly1 = float(lbox[0]), float(lbox[1]), float(lbox[2]), float(lbox[3])
            lcy = (ly0 + ly1) / 2.0
            lcx = (lx0 + lx1) / 2.0

            inside_table = any(
                (t["top"] - 6.0 <= lcy <= t["bottom"] + 6.0) and (t["left"] - 8.0 <= lcx <= t["right"] + 8.0)
                for t in table_entries
            )
            if inside_table:
                continue

            spans = line.get("spans", [])
            line_text = "".join(s.get("text", "") for s in spans)
            line_text = WHITESPACE_RE.sub(" ", line_text).strip()
            if is_noise_line(line_text, ly0, ly1, lx0, lx1, pw, ph):
                continue

            raw_prose_lines.append((lcy, lx0, ly0, lx1, line_text))

    # Merge spans sitting on the same visual horizontal line
    raw_prose_lines.sort(key=lambda it: (it[0], it[1]))
    prose_items = []
    for lcy, lx0, ly0, lx1, ltxt in raw_prose_lines:
        if prose_items and abs(prose_items[-1]["cy"] - lcy) <= 3.5:
            prev = prose_items[-1]
            gap = lx0 - prev["x1"]
            if gap >= 18.0 and len(prev["cells"]) < 6:
                prev["cells"].append(ltxt)
            else:
                prev["cells"][-1] = WHITESPACE_RE.sub(" ", f"{prev['cells'][-1]} {ltxt}").strip()
            prev["x1"] = max(prev["x1"], lx1)
        else:
            prose_items.append({
                "top": ly0,
                "cy": lcy,
                "x1": lx1,
                "kind": "line",
                "cells": [ltxt],
            })

    combined_stream = []
    for p_item in prose_items:
        combined_stream.append({
            "top": p_item["top"],
            "kind": "line",
            "row": p_item["cells"],
        })
    for t_item in table_entries:
        combined_stream.append({
            "top": t_item["top"],
            "kind": "table",
            "rows": t_item["rows"],
        })
    combined_stream.sort(key=lambda item: item["top"])

    table_rows_out = []
    for item in combined_stream:
        if item["kind"] == "line":
            table_rows_out.append(item["row"])
        else:
            for r in item["rows"]:
                table_rows_out.append(r)

    return {
        "pageNumber": page_num_1,
        "wordCount": len(words_out),
        "hasLattice": has_ruled_tables,
        "tokens": tokens,
        "words": words_out,
        "tableRows": table_rows_out,
        "ocrEnginesUsed": [],
        "avgConfidence": 100.0 if words_out else 0.0,
    }


# ---------------------------------------------------------------------------
# Capabilities & Optional GitHub Vision/OCR Engines
# ---------------------------------------------------------------------------

def _probe_http(url: str | None, timeout: float = 0.45) -> bool:
    if not url:
        return False
    base = url.rstrip("/")
    candidates = [base]
    if base.endswith("/v1"):
        candidates.append(base[:-3] + "/health")
        candidates.append(base + "/models")
    else:
        candidates.append(base + "/health")
        candidates.append(base + "/v1/models")
    for target in candidates:
        try:
            req = urllib.request.Request(target, method="GET")
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                if 200 <= resp.status < 500:
                    return True
        except Exception:
            continue
    return False


def _has_onnxtr_weights() -> bool:
    cache_dir = os.path.expanduser(os.environ.get("ONNXTR_CACHE_DIR", "~/.cache/onnxtr/models"))
    if not os.path.isdir(cache_dir):
        return False
    onnx_files = [
        f for f in os.listdir(cache_dir)
        if f.endswith(".onnx") and os.path.getsize(os.path.join(cache_dir, f)) > 100_000
    ]
    has_det = any(f.startswith(("db_", "linknet_", "fast_", "rep_fast_")) for f in onnx_files)
    has_rec = any(f.startswith(("crnn_", "sar_", "master", "vitstr_", "parseq", "viptr_")) for f in onnx_files)
    return has_det and has_rec


def _surya_status() -> tuple[bool, str]:
    if importlib.util.find_spec("surya") is None:
        return False, "not-installed"

    ext_url = os.environ.get("SURYA_INFERENCE_URL")
    if ext_url and _probe_http(ext_url):
        return True, f"external-server ({ext_url})"

    backend = (os.environ.get("SURYA_INFERENCE_BACKEND") or "").lower()
    if backend == "mlx":
        if importlib.util.find_spec("mlx_vlm") is not None and os.environ.get("SURYA_MLX_MODEL"):
            return True, "mlx-apple-silicon"
        return False, "installed (needs mlx-vlm + SURYA_MLX_MODEL)"

    llama_bin = os.environ.get("LLAMA_CPP_BINARY") or shutil.which("llama-server")
    local_gguf = os.environ.get("SURYA_GGUF_LOCAL_MODEL_PATH")
    hf_cache = os.path.expanduser("~/.cache/huggingface/hub/models--datalab-to--surya-ocr-2.5-gguf")
    if llama_bin and ((local_gguf and os.path.isfile(local_gguf)) or os.path.isdir(hf_cache)):
        return True, "llamacpp-gguf"

    return False, "installed (standby: install llama-server/GGUF or set SURYA_INFERENCE_URL)"


def _chandra_status() -> tuple[bool, str]:
    if importlib.util.find_spec("chandra") is None:
        return False, "not-installed"

    vllm_base = os.environ.get("CHANDRA_VLLM_API_BASE") or os.environ.get("VLLM_API_BASE")
    if vllm_base and _probe_http(vllm_base):
        return True, f"vllm-endpoint ({vllm_base})"

    hf_cache = os.path.expanduser("~/.cache/huggingface/hub/models--datalab-to--chandra-ocr-2")
    if os.environ.get("CHANDRA_LOCAL_HF") == "1" and os.path.isdir(hf_cache):
        return True, "local-hf"

    return False, "installed (standby: 4B VLM — set CHANDRA_VLLM_API_BASE or CHANDRA_LOCAL_HF=1)"


def detect_capabilities() -> dict:
    has_rapid = importlib.util.find_spec("rapidocr_onnxruntime") is not None
    has_img2table = importlib.util.find_spec("img2table") is not None
    onnxtr_installed = importlib.util.find_spec("onnxtr") is not None
    onnxtr_ready = onnxtr_installed and _has_onnxtr_weights()
    surya_ready, surya_mode = _surya_status()
    chandra_ready, chandra_mode = _chandra_status()

    engines = {
        "pymupdf": True,
        "pdfplumber": True,
        "rapidocr": has_rapid,
        "img2table": has_img2table and has_rapid,
        "onnxtr": onnxtr_ready,
        "surya": surya_ready,
        "chandra": chandra_ready,
    }
    modes = {
        "pymupdf": "active (native PDF geometry & reading order)",
        "pdfplumber": "active (explicit ruled lattice table extractor)",
        "rapidocr": "active (offline bundled PP-OCRv3 ONNX engine)" if has_rapid else "not-installed",
        "img2table": "active (bordered + borderless table vision via RapidOCR)" if (has_img2table and has_rapid) else "not-installed",
        "onnxtr": "active (local ONNX docTR)" if onnxtr_ready else ("installed (standby: needs cached .onnx weights in ~/.cache/onnxtr/models)" if onnxtr_installed else "not-installed"),
        "surya": surya_mode,
        "chandra": chandra_mode,
    }
    return {
        "available": True,
        "engines": engines,
        "modes": modes,
    }


# ---------------------------------------------------------------------------
# Lightweight HTML Table & Block Parser for Surya / Chandra VLM outputs
# ---------------------------------------------------------------------------

class _VlmHtmlParser(HTMLParser):
    def __init__(self) -> None:
        super().__init__(convert_charrefs=True)
        self.blocks: list[dict] = []
        self._in_table = False
        self._in_row = False
        self._in_cell = False
        self._current_table: list[list[str]] = []
        self._current_row: list[str] = []
        self._cell_parts: list[str] = []
        self._text_parts: list[str] = []
        self._block_tags = {"p", "div", "h1", "h2", "h3", "h4", "li", "figcaption"}

    def handle_starttag(self, tag: str, attrs) -> None:
        t = tag.lower()
        if t == "table":
            self._flush_text()
            self._in_table = True
            self._current_table = []
        elif self._in_table and t == "tr":
            self._in_row = True
            self._current_row = []
        elif self._in_table and self._in_row and t in ("td", "th"):
            self._in_cell = True
            self._cell_parts = []
        elif t == "br":
            if self._in_cell:
                self._cell_parts.append("\n")
            else:
                self._text_parts.append("\n")

    def handle_endtag(self, tag: str) -> None:
        t = tag.lower()
        if t == "table" and self._in_table:
            if self._current_table:
                self.blocks.append({"kind": "table", "rows": self._current_table})
            self._in_table = False
            self._in_row = False
            self._in_cell = False
        elif t == "tr" and self._in_row:
            if any(c.strip() for c in self._current_row):
                self._current_table.append(self._current_row)
            self._in_row = False
        elif t in ("td", "th") and self._in_cell:
            self._current_row.append(clean_cell("".join(self._cell_parts)))
            self._in_cell = False
        elif not self._in_table and t in self._block_tags:
            self._flush_text()

    def handle_data(self, data: str) -> None:
        if self._in_cell:
            self._cell_parts.append(data)
        else:
            self._text_parts.append(data)

    def _flush_text(self) -> None:
        raw = "".join(self._text_parts).strip()
        self._text_parts = []
        if not raw:
            return
        for ln in raw.splitlines():
            clean_ln = WHITESPACE_RE.sub(" ", ln).strip()
            if clean_ln:
                self.blocks.append({"kind": "line", "row": [clean_ln]})

    def finish(self) -> list[dict]:
        self._flush_text()
        return self.blocks


def _parse_vlm_html_to_rows(html_or_md: str) -> tuple[list[list[str]], bool]:
    if not html_or_md:
        return [], False
    if "<table" in html_or_md.lower() or "<div" in html_or_md.lower() or "<p" in html_or_md.lower():
        parser = _VlmHtmlParser()
        parser.feed(html_or_md)
        parser.close()
        rows: list[list[str]] = []
        has_table = False
        for blk in parser.finish():
            if blk["kind"] == "table":
                has_table = True
                rows.extend(blk["rows"])
            else:
                rows.append(blk["row"])
        if rows:
            return rows, has_table

    # Markdown fallback
    rows_md: list[list[str]] = []
    has_md_table = False
    for line in html_or_md.splitlines():
        s = line.strip()
        if not s:
            continue
        if "|" in s and s.count("|") >= 2:
            stripped = s.strip("|")
            cells = [clean_cell(c) for c in stripped.split("|")]
            if all(re.match(r"^:?-{2,}:?$", c or "") for c in cells if c):
                has_md_table = True
                continue
            if any(cells):
                has_md_table = True
                rows_md.append(cells)
        else:
            rows_md.append([WHITESPACE_RE.sub(" ", s).strip()])
    return rows_md, has_md_table


# ---------------------------------------------------------------------------
# Scanned / Weak Page OCR Consensus (RapidOCR + Img2Table + Optional Engines)
# ---------------------------------------------------------------------------

_RAPID_OCR_SINGLETON = None
_ONNXTR_PREDICTOR_SINGLETON = None


def _get_rapid_ocr():
    global _RAPID_OCR_SINGLETON
    if _RAPID_OCR_SINGLETON is None:
        from rapidocr_onnxruntime import RapidOCR
        _RAPID_OCR_SINGLETON = RapidOCR()
    return _RAPID_OCR_SINGLETON


def _split_line_box_to_words(box, line_text: str) -> list[tuple[float, float, float, float, str]]:
    xs = [float(p[0]) for p in box]
    ys = [float(p[1]) for p in box]
    bx0, by0, bx1, by1 = min(xs), min(ys), max(xs), max(ys)
    parts = [p for p in WHITESPACE_RE.split(line_text.strip()) if p]
    if not parts:
        return []
    if len(parts) == 1:
        return [(bx0, by0, bx1, by1, parts[0])]

    total_chars = sum(len(p) for p in parts) + (len(parts) - 1)
    width = max(1.0, bx1 - bx0)
    cursor = 0
    out = []
    for idx, word in enumerate(parts):
        w_start = bx0 + width * (cursor / total_chars)
        w_end = bx0 + width * ((cursor + len(word)) / total_chars)
        out.append((w_start, by0, max(w_start + 1.0, w_end), by1, word))
        cursor += len(word) + 1
    return out


def extract_ocr_page(fitz_doc: pymupdf.Document, page_num_1: int, caps: dict) -> dict:
    from PIL import Image
    import numpy as np
    from img2table.document import Image as Img2TableImage
    from img2table.ocr._types import OCRData, OCRInstance

    fpage = fitz_doc.load_page(page_num_1 - 1)
    rect = fpage.rect
    pw, ph = float(rect.width), float(rect.height)
    inv_mat = ~fpage.transformation_matrix

    # Render once cleanly at 165 DPI (fast on M2 & fits comfortably under 2300px)
    max_dim = max(pw, ph)
    scale = 165.0 / 72.0
    if max_dim * scale > 2300.0:
        scale = 2300.0 / max(1.0, max_dim)

    pix = fpage.get_pixmap(matrix=pymupdf.Matrix(scale, scale), alpha=False)
    img_w, img_h = max(1, pix.width), max(1, pix.height)
    img_bytes = pix.tobytes("png")
    sx = pw / img_w
    sy = ph / img_h

    engines_used: list[str] = []
    rapid_lines = []
    scores: list[float] = []

    if caps["engines"].get("rapidocr"):
        rapid = _get_rapid_ocr()
        raw_res, _ = rapid(img_bytes)
        engines_used.append("RapidOCR")
        for line_idx, item in enumerate(raw_res or []):
            box, txt, conf = item[0], WHITESPACE_RE.sub(" ", str(item[1] or "")).strip(), float(item[2] or 0.0)
            if not txt:
                continue
            xs = [float(p[0]) for p in box]
            ys = [float(p[1]) for p in box]
            lx0, ly0, lx1, ly1 = min(xs), min(ys), max(xs), max(ys)
            px_w = max(1.0, lx1 - lx0)
            # Filter noisy margin watermarks mapped to page coords
            page_x0 = rect.x0 + lx0 * sx
            page_y0 = rect.y0 + ly0 * sy
            page_x1 = rect.x0 + lx1 * sx
            page_y1 = rect.y0 + ly1 * sy
            if is_noise_line(txt, page_y0 - rect.y0, page_y1 - rect.y0, page_x0 - rect.x0, page_x1 - rect.x0, pw, ph):
                continue
            scores.append(conf)
            rapid_lines.append({
                "idx": line_idx,
                "box": box,
                "px_box": (lx0, ly0, lx1, ly1),
                "page_box": (page_x0, page_y0, page_x1, page_y1),
                "text": txt,
                "conf": conf,
                "word_boxes": _split_line_box_to_words(box, txt),
            })

    # Optional OnnxTR augmentation if local ONNX weights exist (adds extra missed small/header tokens)
    if caps["engines"].get("onnxtr"):
        try:
            global _ONNXTR_PREDICTOR_SINGLETON
            if _ONNXTR_PREDICTOR_SINGLETON is None:
                from onnxtr.models import ocr_predictor
                _ONNXTR_PREDICTOR_SINGLETON = ocr_predictor(
                    det_arch="db_mobilenet_v3_large",
                    reco_arch="crnn_mobilenet_v3_small",
                    detect_orientation=False,
                    assume_straight_pages=True,
                )
            arr = np.array(Image.open(io.BytesIO(img_bytes)).convert("RGB"))
            onnx_res = _ONNXTR_PREDICTOR_SINGLETON([arr])
            engines_used.append("OnnxTR")
            if onnx_res.pages and len(rapid_lines) == 0:
                pg0 = onnx_res.pages[0]
                for b in pg0.blocks:
                    for l_idx, ln in enumerate(b.lines):
                        l_txt = " ".join(w.value for w in ln.words).strip()
                        if not l_txt:
                            continue
                        w_boxes = []
                        lxs, lys = [], []
                        for w in ln.words:
                            wx0 = w.geometry[0][0] * img_w
                            wy0 = w.geometry[0][1] * img_h
                            wx1 = w.geometry[1][0] * img_w
                            wy1 = w.geometry[1][1] * img_h
                            lxs.extend([wx0, wx1])
                            lys.extend([wy0, wy1])
                            w_boxes.append((wx0, wy0, wx1, wy1, w.value))
                            scores.append(float(w.confidence or 0.0))
                        lx0, ly0, lx1, ly1 = min(lxs), min(lys), max(lxs), max(lys)
                        rapid_lines.append({
                            "idx": 10000 + l_idx,
                            "box": [[lx0, ly0], [lx1, ly0], [lx1, ly1], [lx0, ly1]],
                            "px_box": (lx0, ly0, lx1, ly1),
                            "page_box": (rect.x0 + lx0 * sx, rect.y0 + ly0 * sy, rect.x0 + lx1 * sx, rect.y0 + ly1 * sy),
                            "text": l_txt,
                            "conf": 0.85,
                            "word_boxes": w_boxes,
                        })
        except Exception:
            pass

    # Cached-OCR Img2Table adapter (zero duplicate OCR pass!)
    table_entries = []
    has_ocr_tables = False
    if caps["engines"].get("img2table") and rapid_lines:
        class _CachedOcrAdapter(OCRInstance):
            def of(self, document):
                records = {0: []}
                w_counter = 0
                for item in rapid_lines:
                    parent_id = f"line_{item['idx']}"
                    conf_int = max(0, min(99, int(round(item["conf"] * 100))))
                    for wx0, wy0, wx1, wy1, wval in item["word_boxes"]:
                        w_counter += 1
                        records[0].append({
                            "id": f"word_{w_counter}",
                            "parent": parent_id,
                            "value": wval,
                            "confidence": conf_int,
                            "x1": int(wx0),
                            "y1": int(wy0),
                            "x2": int(wx1),
                            "y2": int(wy1),
                        })
                return OCRData(records=records) if records[0] else None

        try:
            i2t_doc = Img2TableImage(src=img_bytes)
            extracted_tables = i2t_doc.extract_tables(
                ocr=_CachedOcrAdapter(),
                implicit_rows=True,
                implicit_columns=True,
                borderless_tables=True,
                min_confidence=40,
            ) or []
            engines_used.append("Img2Table")
            for tb in extracted_tables:
                clean_rows = []
                for row_idx in sorted(tb.content.keys()):
                    row_cells = [clean_cell(c.value) for c in tb.content[row_idx]]
                    if any(row_cells):
                        clean_rows.append(row_cells)
                if len(clean_rows) >= 2 and max((len(r) for r in clean_rows), default=0) >= 2:
                    has_ocr_tables = True
                    table_entries.append({
                        "left": float(tb.bbox.x1),
                        "top": float(tb.bbox.y1),
                        "right": float(tb.bbox.x2),
                        "bottom": float(tb.bbox.y2),
                        "rows": clean_rows,
                    })
        except Exception:
            pass

    # Merge RapidOCR word coordinates mapped to PDF space
    words_out = []
    word_texts = []
    for item in rapid_lines:
        for wx0, wy0, wx1, wy1, wtxt in item["word_boxes"]:
            pg_x0 = rect.x0 + wx0 * sx
            pg_y0 = rect.y0 + wy0 * sy
            pg_x1 = rect.x0 + wx1 * sx
            pg_y1 = rect.y0 + wy1 * sy
            words_out.append(to_pdf_word_box(fpage, inv_mat, pg_x0, pg_y0, pg_x1, pg_y1, wtxt))
            word_texts.append(wtxt)

    # Merge detected Img2Table tables + outside RapidOCR lines in Y reading order
    outside_lines = []
    for item in rapid_lines:
        lx0, ly0, lx1, ly1 = item["px_box"]
        lcx = (lx0 + lx1) / 2.0
        lcy = (ly0 + ly1) / 2.0
        inside_table = any(
            (t["top"] - 8.0 <= lcy <= t["bottom"] + 8.0) and (t["left"] - 8.0 <= lcx <= t["right"] + 8.0)
            for t in table_entries
        )
        if not inside_table:
            outside_lines.append((lcy, lx0, ly0, lx1, item["text"]))

    outside_lines.sort(key=lambda x: (x[0], x[1]))
    prose_items = []
    for lcy, lx0, ly0, lx1, ltxt in outside_lines:
        if prose_items and abs(prose_items[-1]["cy"] - lcy) <= max(6.0, 8.0 / sy):
            prev = prose_items[-1]
            gap = lx0 - prev["x1"]
            if gap >= max(24.0, 18.0 / sx) and len(prev["cells"]) < 6:
                prev["cells"].append(ltxt)
            else:
                prev["cells"][-1] = WHITESPACE_RE.sub(" ", f"{prev['cells'][-1]} {ltxt}").strip()
            prev["x1"] = max(prev["x1"], lx1)
        else:
            prose_items.append({
                "top": ly0,
                "cy": lcy,
                "x1": lx1,
                "kind": "line",
                "cells": [ltxt],
            })

    combined_stream = [{"top": p["top"], "kind": "line", "row": p["cells"]} for p in prose_items]
    for tb in table_entries:
        combined_stream.append({"top": tb["top"], "kind": "table", "rows": tb["rows"]})
    combined_stream.sort(key=lambda it: it["top"])

    table_rows_out: list[list[str]] = []
    for item in combined_stream:
        if item["kind"] == "line":
            table_rows_out.append(item["row"])
        else:
            table_rows_out.extend(item["rows"])

    # Optional Chandra VLM / Surya VLM upgrade (only runs when explicitly available/started)
    pil_img = None
    if caps["engines"].get("chandra"):
        try:
            from chandra.model import BatchInputItem as ChandraInput, InferenceManager as ChandraManager
            pil_img = pil_img or Image.open(io.BytesIO(img_bytes)).convert("RGB")
            mgr = ChandraManager(method="hf" if os.environ.get("CHANDRA_LOCAL_HF") == "1" else "vllm")
            ch_res = mgr.generate([ChandraInput(image=pil_img, prompt_type="ocr_layout")])
            if ch_res and not ch_res[0].error and (ch_res[0].html or ch_res[0].markdown):
                ch_rows, ch_has_tbl = _parse_vlm_html_to_rows(ch_res[0].html or ch_res[0].markdown)
                if len(ch_rows) >= len(table_rows_out) * 0.7 or (ch_has_tbl and not has_ocr_tables):
                    table_rows_out = ch_rows
                    has_ocr_tables = has_ocr_tables or ch_has_tbl
                    engines_used.append("Chandra-OCR")
        except Exception:
            pass

    if caps["engines"].get("surya"):
        try:
            from surya.foundation import FoundationPredictor
            from surya.recognition import RecognitionPredictor
            from surya.layout import LayoutPredictor
            pil_img = pil_img or Image.open(io.BytesIO(img_bytes)).convert("RGB")
            foundation = FoundationPredictor()
            rec_pred = RecognitionPredictor(foundation)
            layout_pred = LayoutPredictor(foundation)
            layouts = layout_pred([pil_img])
            rec_out = rec_pred([pil_img], layout_results=layouts)
            engines_used.append("Surya-OCR")
            if rec_out and rec_out[0].text_lines and len(table_rows_out) < 2:
                surya_rows = []
                for tl in rec_out[0].text_lines:
                    txt = WHITESPACE_RE.sub(" ", getattr(tl, "text", "") or "").strip()
                    if txt:
                        surya_rows.append([txt])
                if surya_rows:
                    table_rows_out = surya_rows
        except Exception:
            pass

    avg_conf = round(sum(scores) / len(scores) * 100.0, 2) if scores else 0.0
    return {
        "pageNumber": page_num_1,
        "wordCount": len(words_out),
        "hasLattice": has_ocr_tables,
        "tokens": _tokenize_words_to_tokens(word_texts),
        "words": words_out,
        "tableRows": table_rows_out,
        "ocrEnginesUsed": list(dict.fromkeys(engines_used)),
        "avgConfidence": avg_conf,
    }


def main():
    if "--capabilities" in sys.argv:
        print(json.dumps(detect_capabilities(), ensure_ascii=False))
        return

    if len(sys.argv) < 2:
        print(json.dumps({"available": False, "error": "Usage: python_worker.py <pdf_path> [--pages 1,2,...] [--ocr] | --capabilities"}))
        return

    pdf_path = sys.argv[1]
    use_ocr = "--ocr" in sys.argv
    target_pages = None
    if "--pages" in sys.argv:
        idx = sys.argv.index("--pages")
        if idx + 1 < len(sys.argv):
            parsed = set()
            for part in sys.argv[idx + 1].split(","):
                part = part.strip()
                if part.isdigit():
                    parsed.add(int(part))
            if parsed:
                target_pages = sorted(parsed)

    t0 = time.time()
    try:
        fitz_doc = pymupdf.open(pdf_path)
        total = fitz_doc.page_count
        pages_to_run = target_pages if target_pages else list(range(1, total + 1))
        pages_to_run = [p for p in pages_to_run if 1 <= p <= total]

        caps = detect_capabilities() if use_ocr else None
        plumber_doc = None
        if not use_ocr:
            try:
                plumber_doc = pdfplumber.open(pdf_path)
            except Exception:
                plumber_doc = None

        pages_payload = []
        for pno in pages_to_run:
            if use_ocr:
                pages_payload.append(extract_ocr_page(fitz_doc, pno, caps))
            else:
                pages_payload.append(extract_page(fitz_doc, plumber_doc, pno))

        if plumber_doc is not None:
            plumber_doc.close()
        fitz_doc.close()

        elapsed_ms = int((time.time() - t0) * 1000)
        print(json.dumps({
            "available": True,
            "pageCount": total,
            "elapsedMs": elapsed_ms,
            "pages": pages_payload,
        }, ensure_ascii=False))
    except Exception as exc:
        print(json.dumps({
            "available": False,
            "pageCount": 0,
            "elapsedMs": 0,
            "pages": [],
            "error": str(exc),
        }, ensure_ascii=False))


if __name__ == "__main__":
    main()
