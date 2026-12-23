// PDFs have no embedded cover, so draw page 1 in the browser and save it as the cover, once.
// The PDF library is 350 KB (plus its 1.4 MB worker), so it is only fetched when a PDF here still needs a cover.
// Books further down a long library wait in a template until they are scrolled to; their covers are drawn too.
const roots = [document, ...[...document.querySelectorAll('template#more-books')].map(t => t.content)];
const targets = roots.flatMap(r => [...r.querySelectorAll('[data-pdf-cover]')]).filter(el => el.dataset.pdfCover);
let pdfjs = null;
if (targets.length) {
    pdfjs = await import('/lib/pdfjs/pdf.min.mjs');
    pdfjs.GlobalWorkerOptions.workerSrc = '/lib/pdfjs/pdf.worker.min.mjs';
}
for (const el of targets) {
    const id = el.dataset.pdfCover;
    try {
        const res = await folio.api(`/api/books/${id}/file`);
        if (!res.ok) continue;
        const pdf = await pdfjs.getDocument({ data: await res.arrayBuffer() }).promise;
        const page = await pdf.getPage(1);
        const base = page.getViewport({ scale: 1 });
        const viewport = page.getViewport({ scale: 600 / base.width });
        const canvas = document.createElement('canvas');
        canvas.width = viewport.width;
        canvas.height = viewport.height;
        await page.render({ canvasContext: canvas.getContext('2d'), viewport }).promise;
        const blob = await new Promise(r => canvas.toBlob(r, 'image/jpeg', 0.85));
        const put = await folio.api(`/api/books/${id}/cover`, { method: 'PUT', headers: { 'Content-Type': 'image/jpeg' }, body: blob });
        if (put.ok) {
            const img = document.createElement('img');
            img.src = `/api/books/${id}/cover?size=small&v=${Date.now()}`;
            img.alt = '';
            el.replaceWith(img);
        }
        pdf.destroy();
    } catch (e) {
        console.warn('Could not draw a cover for', id, e);
    }
}
