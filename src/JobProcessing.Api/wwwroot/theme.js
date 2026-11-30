(() => {
  function applyTheme(theme) {
    const isLight = theme === 'light';
    document.documentElement.dataset.theme = isLight ? 'light' : 'dark';
    const button = document.querySelector('#theme-button');
    if (button) {
      button.setAttribute('aria-pressed', String(isLight));
      button.title = isLight ? 'Switch to dark mode' : 'Switch to light mode';
      button.setAttribute('aria-label', button.title);
    }
    document.querySelector('meta[name="theme-color"]')?.setAttribute('content', isLight ? '#ffffff' : '#000000');
  }

  // Apply before styles paint to avoid flashing the wrong theme on navigation.
  let savedTheme;
  try { savedTheme = localStorage.getItem('queue-theme'); } catch {}
  applyTheme(savedTheme === 'light' ? 'light' : 'dark');
  document.addEventListener('DOMContentLoaded', () => {
    applyTheme(document.documentElement.dataset.theme);
    document.querySelector('#theme-button')?.addEventListener('click', () => {
      const theme = document.documentElement.dataset.theme === 'light' ? 'dark' : 'light';
      applyTheme(theme);
      try { localStorage.setItem('queue-theme', theme); } catch {}
    });
  });
  window.addEventListener('storage', event => {
    if (event.key === 'queue-theme') applyTheme(event.newValue);
  });
})();
