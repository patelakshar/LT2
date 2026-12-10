use pdf_inspector::tables::detect_tables as inspector_detect_tables;
use pdf_inspector::{detect_pdf, extract_text_with_positions_pages, TextItem};
use pdf_oxide::document::PdfDocument;
use serde::Serialize;
use std::collections::{HashMap, HashSet};
use std::env;
use std::time::Instant;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct WordBoxOut {
    left: f32,
    right: f32,
    bottom: f32,
    top: f32,
    text: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PageOut {
    page_number: usize,
    word_count: usize,
    tokens: Vec<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    words: Vec<WordBoxOut>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    tables: Vec<Vec<Vec<String>>>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    inspector_words: Vec<WordBoxOut>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    inspector_tables: Vec<Vec<Vec<String>>>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct WorkerResponse {
    ok: bool,
    page_count: usize,
    elapsed_ms: u128,
    #[serde(skip_serializing_if = "Option::is_none")]
    inspector_pdf_type: Option<String>,
    pages: Vec<PageOut>,
    error: Option<String>,
}

fn emit_error(msg: &str) {
    let err = WorkerResponse {
        ok: false,
        page_count: 0,
        elapsed_ms: 0,
        inspector_pdf_type: None,
        pages: Vec::new(),
        error: Some(msg.to_string()),
    };
    if let Ok(json) = serde_json::to_string(&err) {
        println!("{json}");
    }
}

fn tokenize_words(words: &[pdf_oxide::layout::Word]) -> Vec<String> {
    let mut tokens = Vec::with_capacity(words.len());
    for w in words {
        for part in w.text.split_whitespace() {
            let trimmed = part.trim();
            if !trimmed.is_empty() {
                tokens.push(trimmed.to_string());
            }
        }
    }
    tokens
}

fn build_inspector_page_data(items: &[TextItem]) -> (Vec<WordBoxOut>, Vec<Vec<Vec<String>>>) {
    if items.is_empty() {
        return (Vec::new(), Vec::new());
    }

    let mut clean_items: Vec<TextItem> = Vec::with_capacity(items.len());
    let mut out_words = Vec::with_capacity(items.len());
    let mut font_sizes: Vec<f32> = Vec::with_capacity(items.len());

    for it in items {
        let clean = it.text.split_whitespace().collect::<Vec<_>>().join(" ");
        if clean.is_empty() || clean.starts_with("[Image:") {
            continue;
        }
        clean_items.push(it.clone());
        if it.font_size > 0.5 {
            font_sizes.push(it.font_size);
        }
        let w = if it.width > 0.2 { it.width } else { (clean.len() as f32) * (it.height.max(4.0) * 0.45) };
        let h = it.height.max(it.font_size).max(2.0);
        out_words.push(WordBoxOut {
            left: (it.x * 100.0).round() / 100.0,
            right: ((it.x + w) * 100.0).round() / 100.0,
            bottom: (it.y * 100.0).round() / 100.0,
            top: ((it.y + h) * 100.0).round() / 100.0,
            text: clean,
        });
    }

    font_sizes.sort_by(|a, b| a.total_cmp(b));
    let base_font = if font_sizes.is_empty() {
        8.0
    } else {
        font_sizes[font_sizes.len() / 2]
    };

    let mut out_tables = Vec::new();
    for tbl in inspector_detect_tables(&clean_items, base_font, false) {
        let mut rows_out = Vec::new();
        for row in tbl.cells {
            let row_cells: Vec<String> = row
                .into_iter()
                .map(|c| c.split_whitespace().collect::<Vec<_>>().join(" "))
                .collect();
            if row_cells.iter().any(|c| !c.is_empty()) {
                rows_out.push(row_cells);
            }
        }
        if rows_out.len() >= 2 {
            out_tables.push(rows_out);
        }
    }

    (out_words, out_tables)
}

fn extract_one_page(
    doc: &PdfDocument,
    page_idx: usize,
    include_details: bool,
    inspector_by_page: &HashMap<u32, Vec<TextItem>>,
) -> PageOut {
    let raw_words = doc.extract_words(page_idx).unwrap_or_default();
    let tokens = tokenize_words(&raw_words);
    let word_count = tokens.len();

    let mut words = Vec::new();
    let mut tables = Vec::new();
    let mut inspector_words = Vec::new();
    let mut inspector_tables = Vec::new();

    if include_details {
        words.reserve(raw_words.len());
        for w in &raw_words {
            let clean = w.text.split_whitespace().collect::<Vec<_>>().join(" ");
            if clean.is_empty() {
                continue;
            }
            words.push(WordBoxOut {
                left: (w.bbox.x * 100.0).round() / 100.0,
                right: ((w.bbox.x + w.bbox.width) * 100.0).round() / 100.0,
                bottom: (w.bbox.y * 100.0).round() / 100.0,
                top: ((w.bbox.y + w.bbox.height) * 100.0).round() / 100.0,
                text: clean,
            });
        }

        if let Ok(raw_tables) = doc.extract_tables(page_idx) {
            for tbl in raw_tables {
                let mut rows_out = Vec::new();
                for r in tbl.rows {
                    let row_cells: Vec<String> = r
                        .cells
                        .into_iter()
                        .map(|c| c.text.split_whitespace().collect::<Vec<_>>().join(" "))
                        .collect();
                    if row_cells.iter().any(|c| !c.is_empty()) {
                        rows_out.push(row_cells);
                    }
                }
                if !rows_out.is_empty() {
                    tables.push(rows_out);
                }
            }
        }

        let one_based = (page_idx + 1) as u32;
        if let Some(items) = inspector_by_page.get(&one_based) {
            (inspector_words, inspector_tables) = build_inspector_page_data(items);
        }
    }

    PageOut {
        page_number: page_idx + 1,
        word_count,
        tokens,
        words,
        tables,
        inspector_words,
        inspector_tables,
    }
}

fn main() {
    let args: Vec<String> = env::args().collect();
    if args.len() < 2 {
        emit_error("Usage: pdf_rust_worker <pdf_path> [--page <1-based>] [--pages <1,2,3>] [--tables]");
        return;
    }

    let pdf_path = &args[1];
    let mut target_pages: Vec<usize> = Vec::new();
    let mut include_tables = false;

    let mut i = 2;
    while i < args.len() {
        match args[i].as_str() {
            "--tables" => include_tables = true,
            "--page" => {
                if i + 1 < args.len() {
                    if let Ok(p) = args[i + 1].parse::<usize>() {
                        target_pages.push(p);
                    }
                    i += 1;
                }
            }
            "--pages" => {
                if i + 1 < args.len() {
                    for part in args[i + 1].split(',') {
                        if let Ok(p) = part.trim().parse::<usize>() {
                            if !target_pages.contains(&p) {
                                target_pages.push(p);
                            }
                        }
                    }
                    i += 1;
                }
            }
            _ => {}
        }
        i += 1;
    }

    let start = Instant::now();
    let doc = match PdfDocument::open(pdf_path) {
        Ok(d) => d,
        Err(e) => {
            emit_error(&format!("Failed to open PDF: {e}"));
            return;
        }
    };

    let page_count = doc.page_count().unwrap_or(0);
    let inspector_pdf_type = detect_pdf(pdf_path)
        .ok()
        .map(|info| format!("{:?}", info.pdf_type));

    let need_inspector = !target_pages.is_empty() || include_tables;
    let mut inspector_by_page: HashMap<u32, Vec<TextItem>> = HashMap::new();
    if need_inspector {
        let filter_set: Option<HashSet<u32>> = if target_pages.is_empty() {
            None
        } else {
            Some(target_pages.iter().map(|&p| p as u32).collect())
        };
        if let Ok(items) = extract_text_with_positions_pages(pdf_path, filter_set.as_ref()) {
            for it in items {
                inspector_by_page.entry(it.page).or_default().push(it);
            }
        }
    }

    let mut pages = Vec::new();

    if !target_pages.is_empty() {
        pages.reserve(target_pages.len());
        for one_based in target_pages {
            if one_based >= 1 && one_based <= page_count {
                pages.push(extract_one_page(&doc, one_based - 1, true, &inspector_by_page));
            }
        }
    } else {
        pages.reserve(page_count);
        for idx in 0..page_count {
            pages.push(extract_one_page(&doc, idx, include_tables, &inspector_by_page));
        }
    }

    let resp = WorkerResponse {
        ok: true,
        page_count,
        elapsed_ms: start.elapsed().as_millis(),
        inspector_pdf_type,
        pages,
        error: None,
    };

    match serde_json::to_string(&resp) {
        Ok(json) => println!("{json}"),
        Err(e) => emit_error(&format!("JSON serialization error: {e}")),
    }
}
