const message = document.querySelector('#account-message');
function tell(text, error = false) { message.textContent = text; message.classList.toggle('error', error); }
function renderAccount() {
  const admin = window.adminSession.isAdmin;
  document.querySelector('#login-form').hidden = admin;
  document.querySelector('#account-controls').hidden = !admin;
  document.querySelector('#account-title').textContent = admin ? 'Admin account' : 'Admin sign in';
  document.querySelector('#account-description').textContent = admin
    ? `Signed in as ${window.adminSession.username}. Sessions expire after 30 minutes.`
    : 'Sign in to retry failed jobs and manage finished work.';
}
window.addEventListener('admin-session-changed', renderAccount);
window.adminReady.then(renderAccount);
async function submit(path, body) {
  const response = await window.sessionFetch(path, {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body), signal: AbortSignal.timeout(15000)
  });
  if (response.status === 429) throw new Error('Too many attempts. Wait a minute before trying again.');
  if (response.status === 401) throw new Error('Sign-in failed. Check your details, or wait 15 minutes if the account is locked.');
  if (!response.ok) throw new Error(path === '/auth/password'
    ? 'Could not change the password. Check your current password, or refresh and try again.'
    : 'Could not complete this request. Refresh the page and try again.');
  await refreshAdminSession();
}
document.querySelector('#login-form').addEventListener('submit', async event => {
  event.preventDefault();
  const button = event.currentTarget.querySelector('button'); button.disabled = true;
  tell('Signing in…');
  try {
    await submit('/auth/login', { username: document.querySelector('#username').value.trim(), password: document.querySelector('#password').value });
    window.location.assign('/');
  } catch (error) { tell(error.message, true); }
  finally { document.querySelector('#password').value = ''; button.disabled = false; }
});
document.querySelector('#logout').addEventListener('click', async event => {
  const button = event.currentTarget; button.disabled = true;
  try { await submit('/auth/logout', {}); tell('Signed out of all sessions.'); }
  catch (error) { tell(error.message, true); }
  finally { button.disabled = false; }
});
document.querySelector('#password-form').addEventListener('submit', async event => {
  event.preventDefault();
  const form = event.currentTarget; const button = form.querySelector('button');
  const password = document.querySelector('#new-password').value;
  if (password !== document.querySelector('#confirm-password').value) { tell('The new passphrases do not match.', true); return; }
  button.disabled = true;
  try {
    await submit('/auth/password', { currentPassword: document.querySelector('#current-password').value, newPassword: password });
    form.reset(); tell('Password changed. Sign in with your new passphrase.');
  } catch (error) { tell(error.message, true); }
  finally { button.disabled = false; }
});
