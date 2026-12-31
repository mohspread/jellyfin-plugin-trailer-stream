export default function (page) {
    const id = 'e0f6240d-8016-4183-9aaa-18826419106a';
    const enabled = page.querySelector('#tsEnabled'), path = page.querySelector('#tsPath');
    const status = page.querySelector('#tsStatus'), button = page.querySelector('#tsUpdate');
    const last = page.querySelector('#tsLast');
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
      enabled.checked = config.Enabled;
      path.value = config.CustomPath || '';
      await tools(false);
    });
    page.querySelector('form').onsubmit = async function (event) {
      event.preventDefault();
      const config = await ApiClient.getPluginConfiguration(id);
      config.Enabled = enabled.checked;
      config.CustomPath = path.value.trim();
      Dashboard.processPluginConfigurationUpdateResult(await ApiClient.updatePluginConfiguration(id, config));
    };
    button.onclick = () => tools(true);
}
