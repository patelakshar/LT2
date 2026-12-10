import java.awt.geom.Point2D;
import java.io.File;
import java.io.IOException;
import java.util.*;
import java.util.logging.LogManager;
import org.apache.pdfbox.Loader;
import org.apache.pdfbox.contentstream.PDFGraphicsStreamEngine;
import org.apache.pdfbox.cos.COSName;
import org.apache.pdfbox.pdmodel.PDDocument;
import org.apache.pdfbox.pdmodel.PDPage;
import org.apache.pdfbox.pdmodel.common.PDRectangle;
import org.apache.pdfbox.pdmodel.graphics.image.PDImage;
import org.apache.pdfbox.text.PDFTextStripper;
import org.apache.pdfbox.text.TextPosition;

/**
 * Lightweight Apache PDFBox 3.0.4 batch worker.
 * Extracts position-sorted word boxes + ruled vector grid / stream table rows as JSON.
 */
public final class PdfBoxWorker {
    static final class WordBox {
        final double left, right, top, bottom, pageBottom, pageTop;
        final String text;
        WordBox(double left, double right, double top, double bottom, double pageH, String text) {
            this.left = left;
            this.right = right;
            this.top = top;
            this.bottom = bottom;
            this.pageBottom = Math.max(0.0, pageH - bottom);
            this.pageTop = Math.max(this.pageBottom, pageH - top);
            this.text = text;
        }
    }

    static final class Segment {
        final double x1, y1, x2, y2; // top-down Y coordinates
        Segment(double x1, double y1, double x2, double y2) {
            this.x1 = x1; this.y1 = y1; this.x2 = x2; this.y2 = y2;
        }
        boolean isHorizontal() { return Math.abs(y1 - y2) <= 1.5 && Math.abs(x2 - x1) >= 14.0; }
        boolean isVertical() { return Math.abs(x1 - x2) <= 1.5 && Math.abs(y2 - y1) >= 12.0; }
    }

    static final class LineCollector extends PDFGraphicsStreamEngine {
        private final double pageH;
        private final double cropLeft;
        private final double cropBottom;
        private final List<Point2D.Float> currentSubpath = new ArrayList<>();
        private final List<Segment> pending = new ArrayList<>();
        final List<Segment> segments = new ArrayList<>();
        private Point2D.Float curPt = new Point2D.Float(0, 0);

        LineCollector(PDPage page) {
            super(page);
            PDRectangle cb = page.getCropBox();
            this.pageH = cb.getHeight();
            this.cropLeft = cb.getLowerLeftX();
            this.cropBottom = cb.getLowerLeftY();
        }

        private Point2D.Float toTopDown(Point2D p) {
            double x = p.getX() - cropLeft;
            double y = pageH - (p.getY() - cropBottom);
            return new Point2D.Float((float) x, (float) y);
        }

        @Override public void appendRectangle(Point2D p0, Point2D p1, Point2D p2, Point2D p3) {
            Point2D.Float a = toTopDown(p0), b = toTopDown(p1), c = toTopDown(p2), d = toTopDown(p3);
            pending.add(new Segment(a.x, a.y, b.x, b.y));
            pending.add(new Segment(b.x, b.y, c.x, c.y));
            pending.add(new Segment(c.x, c.y, d.x, d.y));
            pending.add(new Segment(d.x, d.y, a.x, a.y));
        }

        @Override public void drawImage(PDImage pdImage) {}
        @Override public void clip(int windingRule) { pending.clear(); currentSubpath.clear(); }

        @Override public void moveTo(float x, float y) {
            curPt = new Point2D.Float(x, y);
            currentSubpath.clear();
            currentSubpath.add(curPt);
        }

        @Override public void lineTo(float x, float y) {
            Point2D.Float nxt = new Point2D.Float(x, y);
            Point2D.Float a = toTopDown(curPt);
            Point2D.Float b = toTopDown(nxt);
            pending.add(new Segment(a.x, a.y, b.x, b.y));
            curPt = nxt;
            currentSubpath.add(nxt);
        }

        @Override public void curveTo(float x1, float y1, float x2, float y2, float x3, float y3) {
            curPt = new Point2D.Float(x3, y3);
            currentSubpath.add(curPt);
        }

        @Override public Point2D getCurrentPoint() { return curPt; }

        @Override public void closePath() {
            if (currentSubpath.size() >= 2) {
                Point2D.Float a = toTopDown(curPt);
                Point2D.Float b = toTopDown(currentSubpath.get(0));
                pending.add(new Segment(a.x, a.y, b.x, b.y));
            }
        }

        @Override public void endPath() { pending.clear(); currentSubpath.clear(); }
        @Override public void strokePath() { segments.addAll(pending); pending.clear(); currentSubpath.clear(); }
        @Override public void fillPath(int windingRule) {
            for (Segment s : pending) {
                double dx = Math.abs(s.x2 - s.x1), dy = Math.abs(s.y2 - s.y1);
                if (dx <= 3.0 || dy <= 3.0) segments.add(s);
            }
            pending.clear();
            currentSubpath.clear();
        }
        @Override public void fillAndStrokePath(int windingRule) { segments.addAll(pending); pending.clear(); currentSubpath.clear(); }
        @Override public void shadingFill(COSName shadingName) {}
    }

    static final class WordCollectorStripper extends PDFTextStripper {
        final List<WordBox> words = new ArrayList<>();
        WordCollectorStripper() throws IOException {
            setSortByPosition(true);
        }

        @Override
        protected void writeString(String text, List<TextPosition> textPositions) throws IOException {
            if (textPositions == null || textPositions.isEmpty()) return;
            StringBuilder sb = new StringBuilder();
            double minX = Double.MAX_VALUE, maxX = -Double.MAX_VALUE;
            double minY = Double.MAX_VALUE, maxY = -Double.MAX_VALUE;
            double pageH = textPositions.get(0).getPageHeight();
            double prevEnd = -1;
            double prevHeight = 8.0;

            for (TextPosition tp : textPositions) {
                String ch = tp.getUnicode();
                if (ch == null || ch.isEmpty()) continue;
                if (ch.trim().isEmpty()) {
                    if (sb.length() > 0) {
                        words.add(new WordBox(minX, maxX, minY, maxY, pageH, sb.toString()));
                        sb.setLength(0);
                        minX = Double.MAX_VALUE; maxX = -Double.MAX_VALUE;
                        minY = Double.MAX_VALUE; maxY = -Double.MAX_VALUE;
                    }
                    prevEnd = -1;
                    continue;
                }

                double x = tp.getXDirAdj();
                double w = Math.max(0.5, tp.getWidthDirAdj());
                double h = Math.max(4.0, tp.getHeightDir());
                double yTop = tp.getYDirAdj() - h;
                double yBot = tp.getYDirAdj() + h * 0.2;

                boolean bigGap = prevEnd >= 0 && (x - prevEnd) > Math.max(1.8, prevHeight * 0.28);
                if (bigGap && sb.length() > 0) {
                    words.add(new WordBox(minX, maxX, minY, maxY, pageH, sb.toString()));
                    sb.setLength(0);
                    minX = Double.MAX_VALUE; maxX = -Double.MAX_VALUE;
                    minY = Double.MAX_VALUE; maxY = -Double.MAX_VALUE;
                }

                sb.append(ch);
                minX = Math.min(minX, x);
                maxX = Math.max(maxX, x + w);
                minY = Math.min(minY, yTop);
                maxY = Math.max(maxY, yBot);
                prevEnd = x + w;
                prevHeight = h;
            }
            if (sb.length() > 0) {
                words.add(new WordBox(minX, maxX, minY, maxY, pageH, sb.toString()));
            }
        }
    }

    private static List<Double> clusterCoords(List<Double> vals, double tol) {
        if (vals.isEmpty()) return Collections.emptyList();
        Collections.sort(vals);
        List<Double> res = new ArrayList<>();
        double sum = vals.get(0);
        int cnt = 1;
        for (int i = 1; i < vals.size(); i++) {
            double v = vals.get(i);
            if (v - (sum / cnt) <= tol) {
                sum += v; cnt++;
            } else {
                res.add(sum / cnt);
                sum = v; cnt = 1;
            }
        }
        res.add(sum / cnt);
        return res;
    }

    private static List<List<String>> buildLatticeRows(List<WordBox> words, List<Segment> segments) {
        List<Segment> hSegs = new ArrayList<>();
        List<Double> vXs = new ArrayList<>();
        for (Segment s : segments) {
            if (s.isHorizontal()) hSegs.add(s);
            else if (s.isVertical()) vXs.add((s.x1 + s.x2) / 2.0);
        }
        List<Double> cols = clusterCoords(vXs, 3.5);
        if (cols.size() < 3) return Collections.emptyList();

        double minCol = cols.get(0);
        double maxCol = cols.get(cols.size() - 1);
        double gridSpanX = Math.max(1.0, maxCol - minCol);
        List<Double> hYs = new ArrayList<>();
        for (Segment s : hSegs) {
            double sl = Math.min(s.x1, s.x2);
            double sr = Math.max(s.x1, s.x2);
            double len = sr - sl;
            boolean touchesLeftCol = cols.stream().anyMatch(cx -> Math.abs(sl - cx) <= 6.0);
            boolean touchesRightCol = cols.stream().anyMatch(cx -> Math.abs(sr - cx) <= 6.0);
            if ((touchesLeftCol && touchesRightCol) || len >= gridSpanX * 0.45) {
                hYs.add((s.y1 + s.y2) / 2.0);
            }
        }
        List<Double> rows = clusterCoords(hYs, 3.0);
        if (rows.size() < 4 || cols.size() < 3) return Collections.emptyList();

        double minX = cols.get(0) - 4.0, maxX = cols.get(cols.size() - 1) + 4.0;
        double minY = rows.get(0) - 4.0, maxY = rows.get(rows.size() - 1) + 4.0;

        int numR = rows.size() - 1;
        int numC = cols.size() - 1;
        if (numR > 180 || numC > 40) return Collections.emptyList();

        List<List<List<WordBox>>> grid = new ArrayList<>(numR);
        for (int r = 0; r < numR; r++) {
            List<List<WordBox>> rowCols = new ArrayList<>(numC);
            for (int c = 0; c < numC; c++) rowCols.add(new ArrayList<>());
            grid.add(rowCols);
        }

        int captured = 0;
        for (WordBox w : words) {
            double cx = (w.left + w.right) / 2.0;
            double cy = (w.top + w.bottom) / 2.0;
            if (cx < minX || cx > maxX || cy < minY || cy > maxY) continue;
            int rIdx = -1, cIdx = -1;
            for (int r = 0; r < numR; r++) {
                if (cy >= rows.get(r) - 2.0 && cy <= rows.get(r + 1) + 2.0) { rIdx = r; break; }
            }
            for (int c = 0; c < numC; c++) {
                if (cx >= cols.get(c) - 2.0 && cx <= cols.get(c + 1) + 2.0) { cIdx = c; break; }
            }
            if (rIdx >= 0 && cIdx >= 0) {
                grid.get(rIdx).get(cIdx).add(w);
                captured++;
            }
        }
        if (captured < Math.max(2, (int) Math.ceil(words.size() * 0.35))) return Collections.emptyList();

        List<List<String>> out = new ArrayList<>();
        for (int r = 0; r < numR; r++) {
            List<String> row = new ArrayList<>(numC);
            boolean nonEmpty = false;
            for (int c = 0; c < numC; c++) {
                List<WordBox> cellWords = grid.get(r).get(c);
                cellWords.sort(Comparator.comparingDouble((WordBox w) -> Math.round(w.top / 4.0)).thenComparingDouble(w -> w.left));
                StringBuilder cell = new StringBuilder();
                for (WordBox cw : cellWords) {
                    if (cell.length() > 0) cell.append(' ');
                    cell.append(cw.text);
                }
                String s = cell.toString().trim();
                if (!s.isEmpty()) nonEmpty = true;
                row.add(s);
            }
            if (nonEmpty) out.add(row);
        }
        return out;
    }

    private static List<List<String>> buildStreamRows(List<WordBox> words) {
        if (words.isEmpty()) return Collections.emptyList();
        List<WordBox> sorted = new ArrayList<>(words);
        sorted.sort(Comparator.comparingDouble((WordBox w) -> (w.top + w.bottom) / 2.0).thenComparingDouble(w -> w.left));

        List<List<WordBox>> lines = new ArrayList<>();
        double curY = (sorted.get(0).top + sorted.get(0).bottom) / 2.0;
        List<WordBox> curLine = new ArrayList<>();
        for (WordBox w : sorted) {
            double wy = (w.top + w.bottom) / 2.0;
            if (Math.abs(wy - curY) <= 4.2) {
                curLine.add(w);
            } else {
                curLine.sort(Comparator.comparingDouble(x -> x.left));
                lines.add(curLine);
                curLine = new ArrayList<>();
                curLine.add(w);
                curY = wy;
            }
        }
        if (!curLine.isEmpty()) {
            curLine.sort(Comparator.comparingDouble(x -> x.left));
            lines.add(curLine);
        }

        // Segment each line by gaps >= 12pt into columns, then project onto shared X centers
        List<List<String>> rawRows = new ArrayList<>();
        List<List<Double>> rowCenters = new ArrayList<>();
        List<Double> allX = new ArrayList<>();
        for (List<WordBox> line : lines) {
            List<String> segs = new ArrayList<>();
            List<Double> xs = new ArrayList<>();
            StringBuilder cur = new StringBuilder();
            double segStart = line.get(0).left;
            double prevR = -1;
            for (WordBox w : line) {
                if (w.text.matches("\\.{4,}")) continue;
                if (prevR >= 0 && (w.left - prevR) >= 12.0 && cur.length() > 0) {
                    segs.add(cur.toString().trim());
                    xs.add(segStart);
                    allX.add(segStart);
                    cur.setLength(0);
                    segStart = w.left;
                }
                if (cur.length() > 0) cur.append(' ');
                cur.append(w.text);
                prevR = w.right;
            }
            if (cur.length() > 0) {
                segs.add(cur.toString().trim());
                xs.add(segStart);
                allX.add(segStart);
            }
            if (!segs.isEmpty()) {
                rawRows.add(segs);
                rowCenters.add(xs);
            }
        }
        if (allX.isEmpty()) return Collections.emptyList();

        List<Double> colAnchors = clusterCoords(allX, 18.0);
        int maxCols = Math.min(24, colAnchors.size());
        List<List<String>> aligned = new ArrayList<>(rawRows.size());
        for (int r = 0; r < rawRows.size(); r++) {
            String[] row = new String[maxCols];
            Arrays.fill(row, "");
            List<String> segs = rawRows.get(r);
            List<Double> xs = rowCenters.get(r);
            for (int i = 0; i < segs.size(); i++) {
                double x = xs.get(i);
                int bestC = 0;
                double bestD = Double.MAX_VALUE;
                for (int c = 0; c < maxCols; c++) {
                    double d = Math.abs(x - colAnchors.get(c));
                    if (d < bestD) { bestD = d; bestC = c; }
                }
                row[bestC] = row[bestC].isEmpty() ? segs.get(i) : row[bestC] + " " + segs.get(i);
            }
            aligned.add(Arrays.asList(row));
        }
        return aligned;
    }

    private static String esc(String s) {
        if (s == null) return "";
        StringBuilder sb = new StringBuilder(s.length() + 8);
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '"' -> sb.append("\\\"");
                case '\\' -> sb.append("\\\\");
                case '\n' -> sb.append("\\n");
                case '\r' -> sb.append("\\r");
                case '\t' -> sb.append("\\t");
                default -> {
                    if (c < 0x20) sb.append(String.format("\\u%04x", (int) c));
                    else sb.append(c);
                }
            }
        }
        return sb.toString();
    }

    public static void main(String[] args) {
        LogManager.getLogManager().reset();
        System.setProperty("org.apache.commons.logging.Log", "org.apache.commons.logging.impl.NoOpLog");
        if (args.length < 1) {
            System.out.println("{\"ok\":false,\"error\":\"Usage: PdfBoxWorker <pdfPath> [--pages 1,2,3]\"}");
            return;
        }
        String pdfPath = args[0];
        Set<Integer> targetPages = new LinkedHashSet<>();
        for (int i = 1; i < args.length; i++) {
            if ("--pages".equals(args[i]) && i + 1 < args.length) {
                for (String p : args[++i].split(",")) {
                    try { targetPages.add(Integer.parseInt(p.trim())); } catch (NumberFormatException ignored) {}
                }
            }
        }

        long t0 = System.currentTimeMillis();
        try (PDDocument doc = Loader.loadPDF(new File(pdfPath))) {
            int total = doc.getNumberOfPages();
            if (targetPages.isEmpty()) {
                for (int p = 1; p <= total; p++) targetPages.add(p);
            }

            StringBuilder json = new StringBuilder();
            json.append("{\"ok\":true,\"pageCount\":").append(total).append(",\"pages\":[");
            boolean firstPage = true;

            for (int pgNum : targetPages) {
                if (pgNum < 1 || pgNum > total) continue;
                PDPage page = doc.getPage(pgNum - 1);

                WordCollectorStripper stripper = new WordCollectorStripper();
                stripper.setStartPage(pgNum);
                stripper.setEndPage(pgNum);
                stripper.getText(doc);
                List<WordBox> words = stripper.words;

                List<Segment> segs = Collections.emptyList();
                try {
                    LineCollector lc = new LineCollector(page);
                    lc.processPage(page);
                    segs = lc.segments;
                } catch (Exception ignored) {}

                List<List<String>> rows = buildLatticeRows(words, segs);
                boolean hasLattice = !rows.isEmpty();
                if (!hasLattice) rows = buildStreamRows(words);

                if (!firstPage) json.append(',');
                firstPage = false;

                json.append("{\"pageNumber\":").append(pgNum)
                    .append(",\"wordCount\":").append(words.size())
                    .append(",\"hasLattice\":").append(hasLattice)
                    .append(",\"words\":[");
                for (int w = 0; w < words.size(); w++) {
                    WordBox wb = words.get(w);
                    if (w > 0) json.append(',');
                    json.append(String.format(Locale.US,
                        "{\"left\":%.2f,\"right\":%.2f,\"bottom\":%.2f,\"top\":%.2f,\"text\":\"%s\"}",
                        wb.left, wb.right, wb.pageBottom, wb.pageTop, esc(wb.text)));
                }
                json.append("],\"tableRows\":[");
                for (int r = 0; r < rows.size(); r++) {
                    if (r > 0) json.append(',');
                    json.append('[');
                    List<String> row = rows.get(r);
                    for (int c = 0; c < row.size(); c++) {
                        if (c > 0) json.append(',');
                        json.append('"').append(esc(row.get(c))).append('"');
                    }
                    json.append(']');
                }
                json.append("]}");
            }

            long elapsed = System.currentTimeMillis() - t0;
            json.append("],\"elapsedMs\":").append(elapsed).append('}');
            System.out.println(json.toString());
        } catch (Exception ex) {
            System.out.println("{\"ok\":false,\"error\":\"" + esc(ex.getMessage()) + "\"}");
        }
    }
}
