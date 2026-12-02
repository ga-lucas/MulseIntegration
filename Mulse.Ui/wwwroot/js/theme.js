(() => {
    const storageKey = 'mulse.theme';
    const systemTheme = window.matchMedia('(prefers-color-scheme: dark)');
    const themes = new Set(['light', 'dark', 'purple', 'green', 'blue', 'high-contrast']);
    let preference = null;

    try {
        const saved = window.localStorage.getItem(storageKey);
        preference = themes.has(saved) ? saved : null;
    } catch (error) {
        console.warn('Mulse could not read the saved appearance preference.', error);
    }

    function applyTheme() {
        const theme = preference ?? (systemTheme.matches ? 'dark' : 'light');
        document.documentElement.dataset.theme = theme;
        document.querySelectorAll('[data-theme-select]').forEach(select => {
            select.value = preference ?? 'system';
        });
    }

    window.mulseTheme = { refresh: applyTheme };
    applyTheme();
    document.addEventListener('DOMContentLoaded', applyTheme);
    document.addEventListener('enhancedload', applyTheme);
    systemTheme.addEventListener('change', () => {
        if (preference === null) {
            applyTheme();
        }
    });

    document.addEventListener('change', event => {
        if (!(event.target instanceof HTMLSelectElement) || !event.target.matches('[data-theme-select]')) {
            return;
        }

        const selected = event.target.value;
        if (selected !== 'system' && !themes.has(selected)) {
            applyTheme();
            return;
        }

        preference = selected === 'system' ? null : selected;
        applyTheme();
        try {
            if (preference === null) {
                window.localStorage.removeItem(storageKey);
            } else {
                window.localStorage.setItem(storageKey, preference);
            }
        } catch (error) {
            console.warn('Mulse could not save the appearance preference. It will apply for this page only.', error);
        }
    });

    window.addEventListener('storage', event => {
        if (event.key === storageKey || event.key === null) {
            preference = themes.has(event.newValue) ? event.newValue : null;
            applyTheme();
        }
    });
})();
