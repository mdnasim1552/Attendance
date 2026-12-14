// The colour theme (remembered on this device), and closing the menus.
(function () {
    const key = 'attendance-theme';
    const root = document.documentElement;

    // One block of colours in app.css each; the names of the dark ones start with "dark".
    const themes = ['light', 'ocean', 'crimson', 'violet', 'sand', 'dark', 'dark-midnight', 'dark-graphite'];

    function wanted() {
        try {
            const saved = localStorage.getItem(key);
            return themes.includes(saved) ? saved : 'light';
        } catch { return 'light'; }
    }

    function apply() {
        const theme = wanted();
        const mode = theme.startsWith('dark') ? 'dark' : 'light'; // Bootstrap's own light / dark
        if (root.getAttribute('data-theme') !== theme) root.setAttribute('data-theme', theme);
        if (root.getAttribute('data-bs-theme') !== mode) root.setAttribute('data-bs-theme', mode);
    }

    window.attendanceTheme = {
        set(theme) {
            try { localStorage.setItem(key, theme); } catch { }
            apply();
        }
    };

    apply();
    // Page changes may rewrite <html>: keep the theme on it.
    new MutationObserver(apply).observe(root, { attributes: true, attributeFilter: ['data-theme', 'data-bs-theme'] });

    document.addEventListener('click', e => {
        // The user's menu closes on a click elsewhere, or on one of its links.
        document.querySelectorAll('details.user-menu[open]').forEach(menu => {
            if (!menu.contains(e.target) || e.target.closest('.menu a')) menu.removeAttribute('open');
        });
        // On phones the sidebar closes after choosing a page.
        if (e.target.closest('.sidebar a')) {
            const toggle = document.getElementById('nav-toggle');
            if (toggle) toggle.checked = false;
        }
    });
})();
