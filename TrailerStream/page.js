'use strict';
const el = id => document.getElementById(id);
const device = Array.from(crypto.getRandomValues(new Uint8Array(16)), n => n.toString(16).padStart(2, '0')).join('');
const client = 'MediaBrowser Client="Trailer Stream", Device="Browser", DeviceId="' + device + '", Version="1.0"';
let token = '';
el('warning').hidden = location.protocol === 'https:' || ['localhost', '127.0.0.1', '[::1]'].includes(location.hostname);

function request(path, method = 'GET', body, keepalive = false) {
    const headers = { Authorization: token ? client + ', Token="' + token + '"' : client };
    if (body !== undefined) headers['Content-Type'] = method === 'PUT' ? 'text/plain' : 'application/json';
    return fetch(path, { method, headers, body, keepalive, redirect: 'error', credentials: 'omit', cache: 'no-store' });
}

async function change(method = 'GET') {
    const file = el('file').files[0];
    el('file').value = '';
    el('message').textContent = '';
    if (method === 'PUT' && (!file || file.size > 262144)) {
        el('message').textContent = file ? 'File too large. Maximum 256 KiB.' : 'Choose a cookies.txt file.';
        return;
    }
    el('remove').disabled = el('connect').disabled = el('logout').disabled = true;
    try {
        if (method !== 'GET') {
            const response = await request('account', method, method === 'PUT' ? file : undefined);
            if (!response.ok) {
                const reason = response.status === 400 ? await response.text() : '';
                el('message').textContent = reason.includes('No signed-in YouTube cookies')
                    ? 'No signed-in YouTube cookies found. Export again while signed in.'
                    : response.status === 400 ? 'Choose a Netscape cookies.txt file.' : 'Could not change the account.';
            }
        }
        const response = await request('account');
        if (!response.ok) throw new Error();
        const state = await response.json();
        el('status').textContent = (state.connected ? 'Connected' : 'Not connected') +
            (state.allowed ? '' : ' · Accounts are turned off');
        el('upload').hidden = !state.allowed;
        el('remove').disabled = !state.connected;
        el('connect').disabled = !state.allowed;
        el('result').textContent = '';
        const last = await request('result');
        if (last.ok) el('result').textContent = (await last.json()).result || '';
    } catch {
        el('message').textContent = 'Could not check the account. Try signing in again.';
    } finally { el('logout').disabled = false; }
}

el('login').onsubmit = async event => {
    event.preventDefault();
    const body = JSON.stringify({ Username: el('username').value, Pw: el('password').value });
    el('password').value = '';
    const button = el('login').querySelector('button');
    button.disabled = true;
    try {
        const response = await request('../Users/AuthenticateByName', 'POST', body);
        if (!response.ok) throw new Error();
        const auth = await response.json();
        token = auth.AccessToken || auth.accessToken;
        if (!token) throw new Error();
        el('username').value = '';
        el('login').hidden = true;
        el('account').hidden = false;
        await change();
    } catch {
        el('message').textContent = 'Sign-in failed. Check your Jellyfin username and password.';
    } finally { button.disabled = false; }
};

function logout() {
    if (token) request('../Sessions/Logout', 'POST', undefined, true).catch(() => {});
    token = '';
    el('account').hidden = true;
    el('upload').hidden = true;
    el('login').hidden = false;
    el('file').value = el('password').value = '';
    el('message').textContent = el('status').textContent = el('result').textContent = '';
}
el('connect').onclick = () => change('PUT');
el('remove').onclick = () => change('DELETE');
el('logout').onclick = logout;
window.addEventListener('pagehide', logout);
