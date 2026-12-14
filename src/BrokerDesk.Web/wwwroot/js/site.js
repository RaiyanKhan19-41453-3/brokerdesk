(function () {
    var toggle = document.getElementById('menuToggle');
    var sidebar = document.getElementById('sidebar');
    if (toggle && sidebar) {
        toggle.addEventListener('click', function () {
            var open = sidebar.classList.toggle('open');
            toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
        });
    }

    // Mark the current nav item.
    var path = window.location.pathname.toLowerCase();
    document.querySelectorAll('.nav-item').forEach(function (a) {
        var href = (a.getAttribute('href') || '').toLowerCase();
        if (href && path.startsWith(href) && href !== '/') a.setAttribute('aria-current', 'page');
    });

    // Print buttons (no inline handlers: Content-Security-Policy script-src 'self').
    document.querySelectorAll('[data-print]').forEach(function (el) {
        el.addEventListener('click', function () { window.print(); });
    });

    // Confirm destructive/financial actions.
    document.querySelectorAll('form[data-confirm]').forEach(function (form) {
        form.addEventListener('submit', function (e) {
            if (!window.confirm(form.getAttribute('data-confirm'))) e.preventDefault();
        });
    });

    // Client-side table quick filter for long lists (progressive enhancement only).
    document.querySelectorAll('[data-table-search]').forEach(function (input) {
        var table = document.getElementById(input.getAttribute('data-table-search'));
        if (!table) return;
        input.addEventListener('input', function () {
            var q = input.value.toLowerCase();
            table.querySelectorAll('tbody tr').forEach(function (row) {
                row.style.display = row.textContent.toLowerCase().includes(q) ? '' : 'none';
            });
        });
    });
})();
