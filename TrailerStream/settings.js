export default function (page) {
    const id = 'e0f6240d-8016-4183-9aaa-18826419106a';
    const enabled = page.querySelector('#tsEnabled'), path = page.querySelector('#tsPath');
    const status = page.querySelector('#tsStatus'), button = page.querySelector('#tsUpdate');
    const last = page.querySelector('#tsLast');
    const allow = page.querySelector('#tsAllow'), file = page.querySelector('#tsFile');
    const connect = page.querySelector('#tsConnect'), remove = page.querySelector('#tsRemove');
    const accountStatus = page.querySelector('#tsAccount');
    async function account(method = 'GET') {
      const upload = file.files[0];
      file.value = '';
      if (method === 'PUT' && (!upload || !upload.size || upload.size > 256 * 1024)) {
        accountStatus.textContent = 'Select a cookies.txt file up to 256 KiB.';
        return;
      }
      file.disabled = connect.disabled = remove.disabled = true;
      accountStatus.textContent = 'Checking…';
      const url = ApiClient.getUrl('TrailerStream/account');
      let failure = '';
      try {
        if (method !== 'GET') {
          const response = await fetch(url, {
            method, redirect: 'error', credentials: 'omit', cache: 'no-store',
            headers: { Authorization: 'MediaBrowser Token="' + ApiClient.accessToken() + '"', 'Content-Type': 'text/plain' },
            body: method === 'PUT' ? upload : undefined
          });
          if (!response.ok) {
            failure = 'Change failed. ';
            if (response.status === 400) failure = (await response.text()).includes('No signed-in YouTube cookies')
              ? 'No signed-in YouTube cookies found. Export again while signed in. ' : 'Choose a Netscape cookies.txt file. ';
          }
        }
      } catch { failure = 'Change failed. '; }
      try {
        const state = await ApiClient.fetch({ url, type: 'GET', dataType: 'json' });
        accountStatus.textContent = failure +
          (state.connected ? 'Connected.' : 'No account stored.') + (state.allowed ? '' : ' Accounts disabled.');
        file.disabled = connect.disabled = !state.allowed;
        remove.disabled = !state.connected;
      } catch { accountStatus.textContent = 'Could not check account status.'; }
    }
    connect.onclick = () => account('PUT');
    remove.onclick = () => account('DELETE');
    page.addEventListener('viewhide', () => { file.value = ''; });
    async function tools(update) {
      button.disabled = true;
      status.textContent = update ? 'Updating…' : 'Checking…';
      try {
        const result = await ApiClient.fetch({
          url: ApiClient.getUrl('TrailerStream/admin/' + (update ? 'update' : 'status')),
          type: update ? 'POST' : 'GET', dataType: 'json'
        });
        status.textContent = result.status + ' · ' + (result.version ?
          'yt-dlp ' + result.version + ' · ' + result.runtime + ' ' + result.jsVersion : 'Not installed');
        last.textContent = 'Last trailer: ' + result.lastResult;
      } catch {
        status.textContent = 'Request failed. Check administrator access, network and server permissions.';
      } finally { button.disabled = false; }
    }
    page.addEventListener('viewshow', async function () {
      const config = await ApiClient.getPluginConfiguration(id);
      const link = page.querySelector('#tsLink');
      const address = new URL(ApiClient.getUrl('TrailerStream/connect'), location.href);
      address.search = address.hash = address.username = address.password = '';
      link.href = link.textContent = address.href;
      page.querySelector('#tsWarning').hidden = address.protocol === 'https:' ||
        ['localhost', '127.0.0.1', '[::1]'].includes(address.hostname);
      enabled.checked = config.Enabled;
      allow.checked = !!config.AllowAccounts;
      await account();
      path.value = config.CustomPath || '';
      await tools(false);
    });
    page.querySelector('form').onsubmit = async function (event) {
      event.preventDefault();
      const config = await ApiClient.getPluginConfiguration(id);
      config.Enabled = enabled.checked;
      config.AllowAccounts = allow.checked;
      config.CustomPath = path.value.trim();
      Dashboard.processPluginConfigurationUpdateResult(await ApiClient.updatePluginConfiguration(id, config));
      await account();
    };
    button.onclick = () => tools(true);
}
