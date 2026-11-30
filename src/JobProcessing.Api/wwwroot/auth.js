// CSRF tokens stay in memory. The session cookie is HttpOnly.
window.adminSession = { isAdmin: false };
window.addEventListener('admin-session-changed', () => {
  const link = document.querySelector('#admin-link');
  if (!link) return;
  const isAdmin = window.adminSession.isAdmin;
  link.querySelector('[data-admin-label]').textContent = isAdmin ? 'Admin' : 'Login';
  link.querySelector('[data-admin-icon]').toggleAttribute('hidden', !isAdmin);
});
window.refreshAdminSession = async function () {
  const response = await fetch('/auth/session', { cache: 'no-store', signal: AbortSignal.timeout(10000) });
  if (!response.ok) throw new Error('Could not check your session. Use HTTPS outside local development.');
  window.adminSession = await response.json();
  document.querySelectorAll('[data-admin-only]').forEach(node => { node.hidden = !window.adminSession.isAdmin; });
  window.dispatchEvent(new Event('admin-session-changed'));
  return window.adminSession;
};
window.adminReady = refreshAdminSession().catch(() => window.adminSession);
window.sessionFetch = async function (path, options = {}) {
  await window.adminReady;
  const headers = new Headers(options.headers);
  if (!['GET', 'HEAD', 'OPTIONS'].includes((options.method || 'GET').toUpperCase())) {
    const session = await refreshAdminSession();
    headers.set('X-CSRF-Token', session.csrfToken);
  }
  const response = await fetch(path, { ...options, headers });
  if (response.status === 401) {
    window.adminSession = { isAdmin: false };
    document.querySelectorAll('[data-admin-only]').forEach(node => { node.hidden = true; });
    window.dispatchEvent(new Event('admin-session-changed'));
  }
  return response;
};
