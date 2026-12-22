// Client-side pagination for any <table data-paginate="N"> (N = rows per page).
// Adds "Showing a-b of n", a page-size picker and Prev / Next under the table. Hidden when everything fits.
(function () {
    function setup(table) {
        var body = table.tBodies[0];
        if (!body) return;
        var rows = Array.prototype.filter.call(body.rows, function (r) { return !r.querySelector('td[colspan]'); });
        var size = parseInt(table.getAttribute('data-paginate'), 10) || 10, page = 0;
        var sizes = [5, 10, 25, 50].filter(function (n) { return n !== size; }).concat([size]).sort(function (a, b) { return a - b; });
        if (rows.length <= Math.min.apply(null, sizes)) return;

        var bar = document.createElement('div');
        bar.className = 'pager';
        bar.innerHTML = '<span class="ct-sub pager-info"></span>' +
            '<label class="pager-size ct-sub">Rows <select class="ct-input ct-input-sm"></select></label>' +
            '<button type="button" class="ct-btn pager-prev">&larr; Prev</button>' +
            '<span class="ct-sub pager-page"></span>' +
            '<button type="button" class="ct-btn pager-next">Next &rarr;</button>';
        var sel = bar.querySelector('select');
        sizes.forEach(function (n) { var o = document.createElement('option'); o.value = n; o.textContent = n; if (n === size) o.selected = true; sel.appendChild(o); });
        var host = table.closest('.ct-table-wrap, .table-responsive') || table;
        host.parentNode.insertBefore(bar, host.nextSibling);

        function show() {
            var pages = Math.max(1, Math.ceil(rows.length / size));
            if (page >= pages) page = pages - 1;
            rows.forEach(function (r, i) { r.style.display = (i >= page * size && i < (page + 1) * size) ? '' : 'none'; });
            var from = rows.length ? page * size + 1 : 0, to = Math.min(rows.length, (page + 1) * size);
            bar.querySelector('.pager-info').textContent = 'Showing ' + from + '\u2013' + to + ' of ' + rows.length;
            bar.querySelector('.pager-page').textContent = 'Page ' + (page + 1) + ' of ' + pages;
            bar.querySelector('.pager-prev').disabled = page === 0;
            bar.querySelector('.pager-next').disabled = page >= pages - 1;
        }
        bar.querySelector('.pager-prev').onclick = function () { if (page > 0) { page--; show(); } };
        bar.querySelector('.pager-next').onclick = function () { page++; show(); };
        sel.onchange = function () { size = parseInt(sel.value, 10); page = 0; show(); };
        show();
    }
    document.addEventListener('DOMContentLoaded', function () {
        Array.prototype.forEach.call(document.querySelectorAll('table[data-paginate]'), setup);
    });
})();