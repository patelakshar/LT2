import contextlib
import json
import logging
import sys
from pathlib import Path

# Keep third-party INFO/DEBUG logs off stdout so C# always parses clean UTF-8 JSON.
logging.disable(logging.INFO)


def _rgb_to_hex(color):
    if not color or len(color) < 3:
        return None
    r = max(0, min(255, int(round(color[0] * 255))))
    g = max(0, min(255, int(round(color[1] * 255))))
    b = max(0, min(255, int(round(color[2] * 255))))
    return f"#{r:02X}{g:02X}{b:02X}"


def _img2table_to_rows(tbl) -> list[list[str]]:
    rows = []
    for k in sorted(tbl.content.keys()):
        row = [" ".join((c.value or "").split()) for c in tbl.content[k]]
        if any(row):
            rows.append(row)
    return rows


def _extract_digital_tables(pdf_path: str, page_number: int) -> list[list[list[str]]]:
    tables: list[list[list[str]]] = []
    try:
        import pdfplumber

        with pdfplumber.open(pdf_path) as plumber_doc:
            p_page = plumber_doc.pages[page_number - 1]
            raw_tables = p_page.extract_tables({"vertical_strategy": "lines", "horizontal_strategy": "lines"}) or []
            if not raw_tables:
                raw_tables = p_page.extract_tables({"vertical_strategy": "text", "horizontal_strategy": "text"}) or []
            for tbl in raw_tables:
                cleaned_tbl = [
                    [" ".join((cell or "").split()) for cell in row]
                    for row in tbl
                    if row and any(cell and cell.strip() for cell in row)
                ]
                if cleaned_tbl:
                    tables.append(cleaned_tbl)
    except Exception:
        pass

    # Second digital table engine: img2table (vector + OpenCV) if pdfplumber returned empty/single-column
    if not tables or all(max((len(r) for r in t), default=0) < 2 for t in tables):
        try:
            from img2table.document import PDF as Img2TablePDF

            with contextlib.redirect_stdout(sys.stderr):
                i2t_doc = Img2TablePDF(src=pdf_path, pages=[page_number - 1])
                raw_i2t = i2t_doc.extract_tables(
                    implicit_rows=True,
                    implicit_columns=True,
                    borderless_tables=True,
                ).get(page_number - 1, [])
            i2t_tables = [_img2table_to_rows(t) for t in raw_i2t]
            i2t_tables = [t for t in i2t_tables if t]
            if i2t_tables and (not tables or sum(len(t) for t in i2t_tables) >= sum(len(t) for t in tables)):
                tables = i2t_tables
        except Exception:
            pass

    return tables


def _boxes_to_grid_rows(boxes, texts) -> list[list[str]]:
    if not boxes or not texts:
        return []
    items = []
    for b, txt in zip(boxes, texts):
        clean = " ".join(str(txt or "").split())
        if not clean:
            continue
        xs = [float(pt[0]) for pt in b]
        ys = [float(pt[1]) for pt in b]
        items.append((min(xs), max(xs), min(ys), max(ys), (min(ys) + max(ys)) / 2.0, clean))
    if not items:
        return []

    items.sort(key=lambda it: (it[4], it[0]))
    lines: list[list[tuple]] = []
    for it in items:
        h = max(4.0, it[3] - it[2])
        if lines:
            avg_y = sum(x[4] for x in lines[-1]) / len(lines[-1])
            avg_h = max(4.0, sum(x[3] - x[2] for x in lines[-1]) / len(lines[-1]))
            if abs(it[4] - avg_y) <= max(h, avg_h) * 0.60:
                lines[-1].append(it)
                continue
        lines.append([it])

    rows = []
    for ln in lines:
        ln.sort(key=lambda it: it[0])
        rows.append([it[5] for it in ln])
    return rows


def _extract_ocr_tables(page) -> tuple[list[list[str]], str]:
    # Lightweight CPU ONNX pipeline (~350MB RAM, ~3-5s/page on both Apple M2 & Windows i7-9700).
    try:
        import pymupdf as fitz

        scale = min(200.0 / 72.0, 2200.0 / max(1.0, float(page.rect.width), float(page.rect.height)))
        pix = page.get_pixmap(matrix=fitz.Matrix(scale, scale))
        png_bytes = pix.tobytes("png")
    except Exception:
        return [], ""

    ocr_rows: list[list[str]] = []
    try:
        from img2table.document import Image as Img2TableImage
        from img2table.ocr import RapidOCR as Img2TableRapidOCR

        with contextlib.redirect_stdout(sys.stderr):
            ocr_wrap = Img2TableRapidOCR()
            img_doc = Img2TableImage(src=png_bytes)
            extracted = img_doc.extract_tables(
                ocr=ocr_wrap,
                implicit_rows=True,
                implicit_columns=True,
                borderless_tables=True,
                min_confidence=45,
            )

        for tbl in extracted:
            t_rows = _img2table_to_rows(tbl)
            if t_rows:
                ocr_rows.extend(t_rows)
    except Exception:
        ocr_rows = []

    if not ocr_rows:
        try:
            from rapidocr import RapidOCR

            with contextlib.redirect_stdout(sys.stderr):
                ocr = RapidOCR()
                res = ocr(png_bytes)
            if getattr(res, "boxes", None) is not None and getattr(res, "txts", None) is not None:
                ocr_rows = _boxes_to_grid_rows(res.boxes, res.txts)
        except Exception:
            ocr_rows = []

    if not ocr_rows:
        return [], ""

    max_cols = max(len(r) for r in ocr_rows)
    for r in ocr_rows:
        while len(r) < max_cols:
            r.append("")

    ocr_text = "\n".join(" | ".join(c for c in r if c) for r in ocr_rows if any(r)).strip()
    return ocr_rows, ocr_text


def analyze_page(pdf_path: str, page_number: int, include_tables: bool = False, include_ocr_tables: bool = False) -> dict:
    import pymupdf as fitz

    doc = fitz.open(pdf_path)
    if page_number < 1 or page_number > len(doc):
        return {"ok": False, "error": f"Page {page_number} out of range (1..{len(doc)})"}

    page = doc[page_number - 1]
    page_w = float(page.rect.width)
    page_h = float(page.rect.height)

    words_raw = page.get_text("words", sort=True)
    words = []
    tokens = []
    for w in words_raw:
        x0, y0, x1, y1, text = float(w[0]), float(w[1]), float(w[2]), float(w[3]), str(w[4]).strip()
        if not text:
            continue
        words.append({
            "left": round(x0, 2),
            "right": round(x1, 2),
            "bottom": round(page_h - y1, 2),
            "top": round(page_h - y0, 2),
            "text": text,
        })
        tokens.append(text)

    # Extract thin horizontal stroke lines & narrow filled horizontal strike rectangles (in PDF bottom-up coords)
    strikes = []
    for d in page.get_drawings():
        stroke_hex = _rgb_to_hex(d.get("color")) or "#000000"
        fill_hex = _rgb_to_hex(d.get("fill")) or "#000000"
        stroke_width = float(d.get("width") or 0.5)
        for item in d.get("items", []):
            kind = item[0]
            if kind == "l":
                p1, p2 = item[1], item[2]
                dx = abs(float(p1.x) - float(p2.x))
                dy = abs(float(p1.y) - float(p2.y))
                if dx >= 4.0 and dy <= 1.2 and stroke_width <= 2.4:
                    pdf_y = page_h - (float(p1.y) + float(p2.y)) / 2.0
                    strikes.append({
                        "left": round(min(float(p1.x), float(p2.x)), 2),
                        "right": round(max(float(p1.x), float(p2.x)), 2),
                        "centerY": round(pdf_y, 2),
                        "height": round(max(0.4, stroke_width), 2),
                        "colorHex": stroke_hex,
                    })
            elif kind == "re":
                rect = item[1]
                rw = abs(float(rect.x1) - float(rect.x0))
                rh = abs(float(rect.y1) - float(rect.y0))
                if rw >= 4.0 and rh <= 1.8:
                    pdf_y = page_h - (float(rect.y0) + float(rect.y1)) / 2.0
                    strikes.append({
                        "left": round(float(rect.x0), 2),
                        "right": round(float(rect.x1), 2),
                        "centerY": round(pdf_y, 2),
                        "height": round(max(0.4, rh), 2),
                        "colorHex": fill_hex if d.get("fill") else stroke_hex,
                    })

    tables = _extract_digital_tables(pdf_path, page_number) if include_tables else []
    ocr_rows, ocr_text = _extract_ocr_tables(page) if include_ocr_tables else ([], "")

    return {
        "ok": True,
        "pageNumber": page_number,
        "pageWidth": round(page_w, 2),
        "pageHeight": round(page_h, 2),
        "wordCount": len(tokens),
        "tokens": tokens,
        "words": words,
        "strikes": strikes,
        "tables": tables,
        "ocrRows": ocr_rows,
        "ocrText": ocr_text,
        "error": None,
    }


def main():
    if len(sys.argv) < 3:
        print(json.dumps({"ok": False, "error": "Usage: pdf_python_engine.py <pdf_path> <page_number> [--tables] [--ocr-tables]"}))
        sys.exit(0)

    pdf_path = sys.argv[1]
    flags = set(sys.argv[3:])
    include_tables = "--tables" in flags
    include_ocr_tables = "--ocr-tables" in flags
    try:
        page_num = int(sys.argv[2])
    except ValueError:
        print(json.dumps({"ok": False, "error": "Invalid page number"}))
        sys.exit(0)

    if not Path(pdf_path).exists():
        print(json.dumps({"ok": False, "error": "PDF file not found"}))
        sys.exit(0)

    try:
        sys.stdout.reconfigure(encoding="utf-8")
        res = analyze_page(
            pdf_path,
            page_num,
            include_tables=include_tables,
            include_ocr_tables=include_ocr_tables,
        )
        print(json.dumps(res, ensure_ascii=False))
    except Exception as ex:
        print(json.dumps({"ok": False, "error": str(ex)}))


if __name__ == "__main__":
    main()
