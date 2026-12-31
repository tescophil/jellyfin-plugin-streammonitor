// Stream Monitor: adds a Live TV card to the library totals on Jellyfin's own dashboard page.
(function () {
    'use strict';

    if (window.__streamMonitorDashboard) { return; }
    window.__streamMonitorDashboard = true;

    var CARD_ID = 'streamMonitorLiveTvCard';
    var REFRESH_MS = 60000;
    // Material's "Live TV" icon, from the same set as the icons on the other cards.
    var ICON = 'M21 6h-7.59l3.29-3.29L16 2l-4 4-4-4-.71.71L10.59 6H3c-1.1 0-2 .89-2 2v12c0 1.1.9 2 2 2h18c1.1 0 2-.9 2-2V8c0-1.11-.9-2-2-2m0 14H3V8h18zM9 10v8l7-4z';
    var page = null;
    var observer = null;
    var timer = null;
    var data = null;

    // One of Jellyfin's own cards, once it has its number: ours is a copy of it, so it follows the theme.
    function findTemplate() {
        // The cards sit straight in a grid, which is called MuiGrid2 on Jellyfin 10.11.
        var values = page.querySelectorAll('.MuiGrid-container > * > .MuiCard-root .MuiTypography-h5, .MuiGrid2-container > * > .MuiCard-root .MuiTypography-h5');
        for (var i = 0; i < values.length; i++) {
            var cell = values[i].closest('.MuiCard-root').parentNode;
            if (cell.id !== CARD_ID && !cell.querySelector('.MuiSkeleton-root') && cell.querySelector('.MuiTypography-body2') && cell.querySelector('svg')) {
                return cell;
            }
        }
        return null;
    }

    function build(template) {
        var cell = template.cloneNode(true);
        cell.id = CARD_ID;
        var icon = cell.querySelector('svg');
        icon.removeAttribute('data-testid');
        icon.innerHTML = '<path d="' + ICON + '"></path>';
        // Keep one label and number to copy, whether the card we copied had one or two.
        var metric = cell.querySelector('.MuiTypography-h5').parentNode;
        while (metric.nextElementSibling && metric.nextElementSibling !== icon) { metric.nextElementSibling.remove(); }
        var second = metric.cloneNode(true);
        metric.parentNode.insertBefore(second, icon);
        // Longer words than on Jellyfin's cards: smaller gaps keep the icon inside a narrow card.
        second.style.marginLeft = icon.style.marginLeft = '8px';
        [[metric, 'Channels'], [second, 'Programmes']].forEach(function (m) {
            m[0].querySelector('.MuiTypography-body2').textContent = m[1];
        });
        return cell;
    }

    function render() {
        if (!page || !data) { return; }
        var cell = page.querySelector('#' + CARD_ID);
        if (!data.Enabled || !data.Channels) {
            if (cell) { cell.remove(); }
            return;
        }
        var template = findTemplate();
        if (!template) { return; }
        cell = cell || build(template);
        // Jellyfin adds its cards as their numbers arrive: stay after the last one.
        if (cell.parentNode !== template.parentNode || cell.nextElementSibling) { template.parentNode.appendChild(cell); }
        var values = cell.querySelectorAll('.MuiTypography-h5');
        [data.Channels, data.Programmes].forEach(function (n, i) {
            var text = Number(n).toLocaleString(document.documentElement.lang || undefined);
            if (values[i].textContent !== text) { values[i].textContent = text; }
        });
    }

    function load() {
        if (!page || document.hidden || !window.ApiClient) { return; }
        window.ApiClient.getJSON(window.ApiClient.getUrl('StreamMonitor/DashboardCard')).then(function (d) {
            data = d;
            render();
        }, function () { });
    }

    function stop() {
        if (observer) { observer.disconnect(); }
        clearInterval(timer);
        page = observer = timer = null;
    }

    function start(el) {
        if (page === el) { return; }
        stop();
        page = el;
        observer = new MutationObserver(render);
        observer.observe(page, { childList: true, subtree: true });
        timer = setInterval(function () {
            if (page && !page.isConnected) { stop(); } else { load(); }
        }, REFRESH_MS);
        render();
        load();
    }

    // Only the dashboard page is ever watched, so nothing runs while someone plays a video.
    document.addEventListener('viewshow', function (e) {
        if (e.target && e.target.id === 'dashboardPage') { start(e.target); } else { stop(); }
    });
    var open = document.getElementById('dashboardPage');
    if (open) { start(open); }
})();
