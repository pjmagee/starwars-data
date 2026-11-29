// Migration 0025: recompute search.chunks.links from markdown prose links too
//
// Problem: 0012 (and ArticleChunkingService.ExtractWikiLinks until this change) only
// read `<a href="https://starwars.fandom.com/wiki/...">` anchors. Chunk text is
// markdown, where anchors survive only inside tables; prose links look like
//   [Tom Angleberger](https://starwars.fandom.com/wiki/Tom_Angleberger "Tom Angleberger")
// so ~93% of chunks had an empty `links` array, Holocron backlink discovery found
// almost nothing and add-edge targets (entities linked in a chunk) were rarely offered.
//
// Fix: recompute `links` from the stored `text` with the same rules as the C#
// extractor (ArticleChunkingService.ExtractWikiLinks / CanonicalWikiUrl):
//   - read both the HTML href and the markdown `](url "title")` shapes;
//   - drop the #fragment, URL-decode the title, re-encode it like .NET
//     Uri.EscapeDataString, so every link equals the page's raw.pages/kg.nodes wikiUrl
//     (e.g. Echani_%28martial_art%29%2FLegends);
//   - drop non-article namespaces (File:, Category:, Special:, ...);
//   - dedupe, keeping first-occurrence order.
// Keep this file and the C# in step. The Unit tests in ChunkWikiLinkExtractionTests
// pin the C# side.
//
// Embeddings, text and pageContentHash are untouched (a chunking run skips unchanged
// pages by pageContentHash, so it would never refresh these).
//
// Runs client-side because the server has no URL decode/encode operators. Walks
// _id ranges in batches (projection: text + links only) and writes only documents
// whose array changes, so memory stays flat on an ~800k-chunk collection and a
// re-run (or a resume after an interrupted run) is cheap and gives the same result.
// The `links_1` multikey index from 0012 is maintained by the writes.
//
// Idempotent: the computed value depends only on `text`; unchanged docs are skipped.

globalThis.__currentMigration = {
  id: "0025-chunk-links-markdown",
  description: "Recompute search.chunks.links from markdown + HTML wiki links in kg.nodes.wikiUrl form",

  up(db) {
    const WIKI_BASE = "https://starwars.fandom.com/wiki/";
    // Same pattern as ArticleChunkingService.WikiLinkRegex: group 1 = HTML href,
    // group 2 = markdown URL (one level of balanced literal parentheses allowed).
    const LINK_RE = /href="(https:\/\/starwars\.fandom\.com\/wiki\/[^"]+)"|\]\((https:\/\/starwars\.fandom\.com\/wiki\/(?:[^\s()"]|\([^\s()"]*\))+)/g;
    const NON_ARTICLE_NAMESPACES = new Set(
      [
        "File", "Image", "Category", "Special", "Template", "Template_talk", "Help",
        "Wookieepedia", "Wookieepedia_talk", "User", "User_talk", "User_blog", "Talk",
        "Forum", "MediaWiki", "Module", "Message_Wall", "Board", "Thread",
        "Category_talk", "File_talk",
      ].map((n) => n.toLowerCase()),
    );

    // .NET Uri.UnescapeDataString: decode %XX runs as UTF-8, leave invalid runs as-is.
    const unescape = (s) =>
      s.replace(/(?:%[0-9A-Fa-f]{2})+/g, (run) => {
        try {
          return decodeURIComponent(run);
        } catch (e) {
          return run;
        }
      });
    // .NET Uri.EscapeDataString: everything but A-Z a-z 0-9 - _ . ~ is %XX (uppercase).
    // encodeURIComponent additionally leaves ! ' ( ) * alone, so encode those too.
    const escape = (s) =>
      encodeURIComponent(s).replace(/[!'()*]/g, (c) => "%" + c.charCodeAt(0).toString(16).toUpperCase());

    const canonical = (href) => {
      if (!href || !href.startsWith(WIKI_BASE)) return null;
      let path = href.substring(WIKI_BASE.length);
      const hash = path.indexOf("#");
      if (hash >= 0) path = path.substring(0, hash);
      const title = unescape(path);
      if (title.length === 0) return null;
      const colon = title.indexOf(":");
      if (colon > 0 && NON_ARTICLE_NAMESPACES.has(title.substring(0, colon).toLowerCase())) return null;
      try {
        return WIKI_BASE + escape(title);
      } catch (e) {
        return null; // lone surrogate — not a real page title
      }
    };

    const extract = (text) => {
      if (!text) return [];
      const seen = new Set();
      const out = [];
      for (const m of text.matchAll(LINK_RE)) {
        const url = canonical(m[1] !== undefined ? m[1] : m[2]);
        if (url !== null && !seen.has(url)) {
          seen.add(url);
          out.push(url);
        }
      }
      return out;
    };

    const sameArray = (a, b) => {
      if (!Array.isArray(a) || a.length !== b.length) return false;
      for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
      return true;
    };

    const chunks = db.getCollection("search.chunks");
    const total = chunks.estimatedDocumentCount();
    const before = chunks.countDocuments({ "links.0": { $exists: true } });
    print(`    ${before} of ~${total} chunks have links before the backfill. Recomputing in batches...`);

    const BATCH = 1000;
    const start = Date.now();
    let lastId = null;
    let scanned = 0;
    let modified = 0;
    let skippedNoText = 0;
    let nextReport = 50000;
    for (;;) {
      const filter = lastId === null ? {} : { _id: { $gt: lastId } };
      // mongosh find() takes the projection itself as the 2nd argument (not { projection }).
      const docs = chunks.find(filter, { text: 1, links: 1 }).sort({ _id: 1 }).limit(BATCH).toArray();
      if (docs.length === 0) break;
      const ops = [];
      for (const d of docs) {
        // Never derive links from a missing text field: that would wipe the array.
        if (typeof d.text !== "string") {
          skippedNoText++;
          continue;
        }
        const links = extract(d.text);
        if (!sameArray(d.links, links)) ops.push({ updateOne: { filter: { _id: d._id }, update: { $set: { links } } } });
      }
      if (ops.length > 0) modified += chunks.bulkWrite(ops, { ordered: false }).modifiedCount;
      scanned += docs.length;
      lastId = docs[docs.length - 1]._id;
      if (scanned === docs.length && skippedNoText === docs.length) {
        throw new Error("First batch came back without a text field — projection is wrong; aborting before any write.");
      }
      if (scanned >= nextReport) {
        print(`      ${scanned} scanned, ${modified} updated (${((Date.now() - start) / 1000).toFixed(0)}s)`);
        nextReport += 50000;
      }
    }

    const after = chunks.countDocuments({ "links.0": { $exists: true } });
    const elapsedSec = ((Date.now() - start) / 1000).toFixed(1);
    print(`    Scanned ${scanned}, updated ${modified}, skipped ${skippedNoText} without text, in ${elapsedSec}s. Chunks with links: ${before} -> ${after}.`);
    return { scanned, modified, skippedNoText, before, after };
  },
};
