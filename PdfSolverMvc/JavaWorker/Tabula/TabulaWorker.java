import com.google.gson.Gson;
import com.google.gson.GsonBuilder;
import org.apache.pdfbox.pdmodel.PDDocument;
import technology.tabula.ObjectExtractor;
import technology.tabula.Page;
import technology.tabula.Rectangle;
import technology.tabula.RectangularTextContainer;
import technology.tabula.Table;
import technology.tabula.detectors.NurminenDetectionAlgorithm;
import technology.tabula.extractors.BasicExtractionAlgorithm;
import technology.tabula.extractors.SpreadsheetExtractionAlgorithm;

import java.io.File;
import java.util.*;
import java.util.logging.LogManager;

/**
 * Isolated tabula-java v1.0.5 batch worker (uses PDFBox 2.0.24 via JavaWorker/Tabula/lib/*).
 * Runs Tabula's Nurminen lattice + stream table extraction and emits compact JSON to stdout.
 */
public final class TabulaWorker {
    static final class PagePayload {
        int pageNumber;
        String method;
        boolean hasLattice;
        int tableCount;
        List<List<String>> tableRows = new ArrayList<>();
    }

    static final class WorkerPayload {
        boolean available = true;
        int pageCount;
        long elapsedMs;
        Map<String, PagePayload> pages = new LinkedHashMap<>();
        String error;
    }

    public static void main(String[] args) {
        System.setProperty("org.slf4j.simpleLogger.defaultLogLevel", "off");
        try {
            LogManager.getLogManager().reset();
        } catch (Exception ignored) {
        }

        Gson gson = new GsonBuilder().disableHtmlEscaping().create();
        WorkerPayload out = new WorkerPayload();

        if (args.length < 1) {
            out.available = false;
            out.error = "Usage: TabulaWorker <pdf_path> [--pages 1,2,3]";
            System.out.println(gson.toJson(out));
            return;
        }

        File pdfFile = new File(args[0]);
        if (!pdfFile.exists() || !pdfFile.isFile()) {
            out.available = false;
            out.error = "File not found: " + args[0];
            System.out.println(gson.toJson(out));
            return;
        }

        Set<Integer> requestedPages = new LinkedHashSet<>();
        for (int i = 1; i < args.length; i++) {
            if ("--pages".equals(args[i]) && i + 1 < args.length) {
                for (String part : args[i + 1].split(",")) {
                    try {
                        int p = Integer.parseInt(part.trim());
                        if (p > 0) requestedPages.add(p);
                    } catch (NumberFormatException ignored) {
                    }
                }
                i++;
            }
        }

        long t0 = System.currentTimeMillis();
        SpreadsheetExtractionAlgorithm latticeAlgo = new SpreadsheetExtractionAlgorithm();
        BasicExtractionAlgorithm streamAlgo = new BasicExtractionAlgorithm();
        NurminenDetectionAlgorithm detector = new NurminenDetectionAlgorithm();

        try (PDDocument doc = PDDocument.load(pdfFile)) {
            out.pageCount = doc.getNumberOfPages();
            List<Integer> targetPages = new ArrayList<>();
            if (requestedPages.isEmpty()) {
                for (int p = 1; p <= out.pageCount; p++) targetPages.add(p);
            } else {
                for (int p : requestedPages) {
                    if (p >= 1 && p <= out.pageCount) targetPages.add(p);
                }
            }

            try (ObjectExtractor oe = new ObjectExtractor(doc)) {
                for (int pNum : targetPages) {
                    PagePayload pp = new PagePayload();
                    pp.pageNumber = pNum;
                    try {
                        Page page = oe.extract(pNum);
                        List<Table> chosenTables = new ArrayList<>();
                        boolean isLattice = false;

                        if (latticeAlgo.isTabular(page)) {
                            List<Table> lat = latticeAlgo.extract(page);
                            if (lat != null && !lat.isEmpty()) {
                                int totalCells = lat.stream().mapToInt(t -> t.getRowCount() * t.getColCount()).sum();
                                if (totalCells >= 4) {
                                    chosenTables = lat;
                                    isLattice = true;
                                }
                            }
                        }

                        if (!isLattice) {
                            List<Table> streamTables = new ArrayList<>();
                            try {
                                List<Rectangle> areas = detector.detect(page);
                                if (areas != null && !areas.isEmpty()) {
                                    for (Rectangle area : areas) {
                                        List<Table> sub = streamAlgo.extract(page.getArea(area));
                                        if (sub != null) streamTables.addAll(sub);
                                    }
                                }
                            } catch (Exception ignored) {
                            }
                            if (streamTables.isEmpty()) {
                                List<Table> whole = streamAlgo.extract(page);
                                if (whole != null) streamTables.addAll(whole);
                            }
                            chosenTables = streamTables;
                        }

                        pp.hasLattice = isLattice;
                        pp.method = isLattice ? "tabula-lattice" : "tabula-stream";
                        pp.tableCount = chosenTables.size();

                        int maxCols = 0;
                        for (Table tbl : chosenTables) {
                            for (List<RectangularTextContainer> row : tbl.getRows()) {
                                List<String> cells = new ArrayList<>(row.size());
                                boolean any = false;
                                for (RectangularTextContainer cell : row) {
                                    String txt = cell == null ? "" : cell.getText(false);
                                    txt = txt == null ? "" : txt.replace('\r', ' ').replace('\n', ' ').replaceAll("\\s{2,}", " ").trim();
                                    if (!txt.isEmpty()) any = true;
                                    cells.add(txt);
                                }
                                if (any) {
                                    if (cells.size() > maxCols) maxCols = cells.size();
                                    pp.tableRows.add(cells);
                                }
                            }
                        }

                        if (maxCols > 0) {
                            for (List<String> r : pp.tableRows) {
                                while (r.size() < maxCols) r.add("");
                            }
                        }
                    } catch (Exception pageEx) {
                        pp.method = "error";
                    }
                    out.pages.put(String.valueOf(pNum), pp);
                }
            }
        } catch (Exception ex) {
            out.available = false;
            out.error = ex.getClass().getSimpleName() + ": " + ex.getMessage();
        }

        out.elapsedMs = System.currentTimeMillis() - t0;
        System.out.println(gson.toJson(out));
    }
}
