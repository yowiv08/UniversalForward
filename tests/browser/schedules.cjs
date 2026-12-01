const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const pageSource = require('./page-source.cjs');
const output = path.resolve(__dirname, '../../artifacts/channel-schedules-ui/checks');

function scheduleHost() {
  window.calls = [];
  window.scheduleRules = [];
  window.scheduleCatalog = [
    { id: 'a', label: '主力渠道 <img src=x onerror=alert(1)>', enabled: true },
    { id: 'b', label: '备用渠道', enabled: false }
  ];
  window.failScheduleSave = false;
  window.failScheduleRead = false;
  window.Router2API = { request: async (method, route, body) => {
    window.calls.push({ method, route, body: structuredClone(body) });
    if (route === 'appearance/settings') return { mode: body?.mode || 'light' };
    if (route === 'execution/settings') return { defaultHostAttempts: 1, execution: {} };
    if (route === 'accounts') return { accounts: scheduleCatalog.map(channel => ({ ...channel,
      baseUrl: 'https://upstream.example', models: ['model'], keys: [], endpoints: ['/v1/responses'] })) };
    if (route === 'schedules') {
      if (window.failScheduleRead) throw Error('定时配置读取失败，自动切换已暂停。');
      return { timeZone: 'UTC+8', serverTimeUtc: '2026-12-01T04:00:00Z', checkedAtUtc: '2026-12-01T04:00:00Z',
        channels: structuredClone(scheduleCatalog), rules: structuredClone(scheduleRules).map(rule => ({ ...rule,
          missingChannelIds: [...rule.enableChannelIds, ...rule.disableChannelIds].filter(id => !scheduleCatalog.some(channel => channel.id === id)) })) };
    }
    if (route === 'schedules/preview') {
      if (body.cron.split(/\s+/).length !== 5 || !/^\d+ \d+ \* \* (\*|1-5)$/.test(body.cron)) throw Error('请输入有效的五段 Cron，不含秒和年份。');
      const [minute, hour] = body.cron.split(' ').map(Number);
      return { timeZone: 'UTC+8', nextRuns: Array.from({ length: 5 }, (_, i) => new Date(Date.UTC(2026, 11, 2 + i, hour - 8, minute)).toISOString()) };
    }
    if (route === 'schedules/save') {
      if (window.failScheduleSave) throw Error('定时配置保存失败，请检查插件数据目录权限。');
      const rule = { ...structuredClone(body), id: body.id || 'rule-' + (scheduleRules.length + 1), nextRunAtUtc: '2026-12-02T00:00:00Z' };
      const index = scheduleRules.findIndex(item => item.id === rule.id);
      if (index < 0) scheduleRules.push(rule); else scheduleRules[index] = rule;
      return { rule: structuredClone(rule) };
    }
    if (route === 'schedules/enabled') { scheduleRules.find(rule => rule.id === body.id).enabled = body.enabled; return {}; }
    if (route === 'schedules/delete') { window.scheduleRules = scheduleRules.filter(rule => rule.id !== body.id); return { deleted: true }; }
    throw Error('Unexpected route: ' + route);
  } };
}

(async () => {
  fs.mkdirSync(output, { recursive: true });
  const source = pageSource().replace('<head>', '<head><script>(' + scheduleHost + ')();</script>');
  const html = '<html><head><meta name="viewport" content="width=device-width,initial-scale=1"><style>html,body{margin:0}iframe{border:0;width:100%;height:100vh;display:block}</style></head><body><iframe sandbox="allow-scripts allow-forms"></iframe><script>document.querySelector("iframe").srcdoc=' + JSON.stringify(source).replaceAll('<', '\\u003c') + '</script></body></html>';
  const server = http.createServer((_, response) => { response.setHeader('Content-Type', 'text/html; charset=utf-8'); response.end(html); });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1440, height: 1000 }, timezoneId: 'America/Los_Angeles' });
    const errors = []; page.on('pageerror', error => { errors.push(error.message); console.error('Page error:', error.message); });
    await page.goto(`http://127.0.0.1:${server.address().port}`);
    const frame = page.frameLocator('iframe');
    const scriptFrame = page.frames().find(item => item.parentFrame());
    await frame.locator('.channel-card').first().waitFor();
    await frame.locator('#openSchedules').click();
    await frame.locator('#scheduleList').getByRole('heading', { name: '还没有定时规则' }).waitFor();
    assert.equal(await frame.locator('#openSchedules').innerText(), '定时');
    assert.equal(await frame.locator('#schedulesTitle').innerText(), '定时');
    assert.equal(await frame.locator('#openSchedules').getAttribute('aria-current'), 'page');
    assert.equal(await frame.locator('#channelsWorkspace').isVisible(), false);
    await frame.locator('#scheduleAdd').click();
    assert.equal(await frame.locator('#schedulePreviewDetails').getAttribute('open'), null);
    await frame.locator('#scheduleNextRun').filter({ hasText: '08:00' }).waitFor();
    await frame.locator('#schedulePreviewDetails > summary').click();
    await frame.locator('#scheduleNextRuns li').nth(4).waitFor();
    assert.match(await frame.locator('#scheduleNextRuns li').first().innerText(), /08:00/, 'UTC+8 preview must ignore browser timezone');
    await frame.locator('#scheduleCron').fill('0 0 8 * * *');
    await frame.locator('#schedulePreviewStatus').filter({ hasText: '五段' }).waitFor();
    assert.equal(await frame.locator('#scheduleNextRuns li').count(), 0);
    await frame.getByRole('button', { name: '每天 08:00', exact: true }).click();
    await frame.locator('#scheduleNextRuns li').nth(4).waitFor();
    await frame.locator('#scheduleName').fill('早间切换 <script>bad()</script>');
    assert.equal(await frame.locator('#scheduleChoices tr').count(), 2, 'Each channel appears only once in the action table');
    await frame.locator('#scheduleChoices [data-schedule-channel=a][data-schedule-action=enable]').check();
    assert.equal(await frame.locator('#scheduleChoices [data-schedule-channel=a][data-schedule-action=disable]').isEnabled(), false);
    await frame.locator('#scheduleChannelSearch').fill('备用');
    await frame.locator('#scheduleChoices [data-schedule-channel=b][data-schedule-action=disable]').check();
    assert.equal(await frame.locator('#scheduleEnableCount').innerText(), '1');
    assert.equal(await frame.locator('#scheduleDisableCount').innerText(), '1');
    await scriptFrame.evaluate(() => { window.failScheduleSave = true; });
    await frame.locator('#scheduleSave').click();
    await frame.locator('#scheduleFormError').filter({ hasText: '保存失败' }).waitFor();
    assert.equal(await frame.locator('#scheduleEditor').isVisible(), true);
    assert.equal(await frame.locator('#scheduleName').inputValue(), '早间切换 <script>bad()</script>');
    await scriptFrame.evaluate(() => { window.failScheduleSave = false; });
    await frame.locator('#scheduleSave').click();
    await frame.locator('#scheduleEditor').waitFor({ state: 'hidden' });
    const card = frame.locator('.schedule-row[data-rule-id="rule-1"]'); await card.waitFor();
    assert.equal(await card.locator('h2').innerText(), '早间切换 <script>bad()</script>');
    assert.equal(await card.locator('script, img').count(), 0);
    const saved = await scriptFrame.evaluate(() => calls.filter(call => call.route === 'schedules/save').at(-1).body);
    assert.deepEqual(saved.enableChannelIds, ['a']); assert.deepEqual(saved.disableChannelIds, ['b']);
    assert.equal(Object.hasOwn(saved, 'keys'), false);
    await card.getByRole('button', { name: '暂停', exact: true }).click();
    await card.getByRole('button', { name: '启用', exact: true }).waitFor();
    await card.getByRole('button', { name: '启用', exact: true }).click();
    await card.getByRole('button', { name: '暂停', exact: true }).waitFor();
    await scriptFrame.evaluate(() => {
      scheduleRules[0].lastRun = { scheduledAtUtc: '2026-12-01T00:00:00Z', status: 'partial', message: '本组启用未完成，保留原渠道状态。',
        actions: [{ channelId: 'a', enabled: true, status: 'failed', message: '渠道配置同时被修改。' }] };
    });
    await frame.locator('#scheduleReload').click();
    await card.locator('.schedule-run-toggle').filter({ hasText: '部分完成' }).waitFor();
    await card.locator('.schedule-run-toggle').click();
    await card.getByText('渠道配置同时被修改。', { exact: false }).waitFor();
    await scriptFrame.evaluate(() => {
      scheduleRules.push({ id: 'noon', name: '午间备用', enabled: false, cron: '0 12 * * *', enableChannelIds: ['b'], disableChannelIds: ['a'] });
    });
    await frame.locator('#scheduleReload').click();
    await frame.locator('.schedule-row[data-rule-id=noon]').waitFor();
    assert.equal(await card.locator('.schedule-run-toggle').getAttribute('aria-expanded'), 'true', 'Refresh keeps execution details expanded');
    await frame.locator('#scheduleFilter').fill('备用');
    assert.equal(await frame.locator('.schedule-row').count(), 2, 'Search includes channel names');
    await frame.locator('#scheduleFilter').fill('0 12');
    assert.equal(await frame.locator('.schedule-row').count(), 1, 'Search includes Cron');
    await frame.locator('#scheduleStateFilter').selectOption('paused');
    assert.equal(await frame.locator('.schedule-row h2').innerText(), '午间备用');
    await frame.locator('#scheduleStateFilter').selectOption('enabled');
    await frame.locator('#scheduleList').getByRole('heading', { name: '没有匹配的规则' }).waitFor();
    await frame.getByRole('button', { name: '清空筛选', exact: true }).click();
    assert.equal(await frame.locator('.schedule-row').count(), 2);
    assert.equal(await card.locator('.schedule-run-toggle').getAttribute('aria-expanded'), 'true');
    await page.screenshot({ path: path.join(output, 'schedules-desktop.png') });
    await scriptFrame.evaluate(() => {
      window.scheduleRules = scheduleRules.filter(rule => rule.id !== 'noon');
      window.scheduleCatalog = scheduleCatalog.filter(channel => channel.id !== 'b');
    });
    await frame.locator('#scheduleReload').click();
    await card.getByText('引用的渠道已删除，本组不会执行，请编辑规则。', { exact: true }).waitFor();
    await card.getByRole('button', { name: '编辑', exact: true }).click();
    assert.equal(await frame.locator('#scheduleChoices [data-schedule-channel=b][data-schedule-action=disable]').isChecked(), true);
    await frame.locator('#scheduleChoices [data-schedule-channel=b][data-schedule-action=disable]').uncheck();
    await page.setViewportSize({ width: 390, height: 844 });
    await frame.locator('#scheduleNextRuns li').nth(4).waitFor({ state: 'attached' });
    assert.equal(await frame.locator('#scheduleEditor').evaluate(node => node.scrollWidth <= node.clientWidth + 1), true);
    const saveBox = await frame.locator('#scheduleSave').boundingBox();
    assert.ok(saveBox.y >= 0 && saveBox.y + saveBox.height <= 844, 'Save must remain visible on mobile');
    await page.screenshot({ path: path.join(output, 'schedules-editor-mobile.png') });
    await frame.locator('#scheduleSave').click();
    await frame.locator('#scheduleEditor').waitFor({ state: 'hidden' });
    for (const width of [320, 360, 390]) {
      await page.setViewportSize({ width, height: 844 });
      for (const id of ['showChannels', 'openJournal', 'openSchedules']) {
        const box = await frame.locator('#' + id).boundingBox();
        assert.ok(box.x >= 0 && box.x + box.width <= width, id + ' must fit ' + width + 'px navigation');
      }
      assert.equal(await scriptFrame.evaluate(() => document.body.scrollWidth <= innerWidth), true);
      assert.equal(await frame.locator('#schedulesWorkspace').evaluate(node => node.scrollWidth <= node.clientWidth + 1), true,
        'Rules and filters must fit ' + width + 'px without horizontal scrolling');
    }
    assert.equal(await scriptFrame.evaluate(() => document.body.scrollWidth <= innerWidth), true);
    await page.screenshot({ path: path.join(output, 'schedules-mobile.png') });
    await frame.locator('.workspace-header [data-appearance-mode=dark]').click();
    await frame.locator('#appearanceStatus').waitFor({ state: 'hidden' });
    await page.screenshot({ path: path.join(output, 'schedules-mobile-dark.png') });
    await scriptFrame.evaluate(() => { window.failScheduleRead = true; });
    await frame.locator('#scheduleReload').click();
    await frame.locator('#scheduleStatus').filter({ hasText: '读取失败' }).waitFor();
    assert.equal(await frame.locator('.schedule-row').count(), 1, 'Read errors retain the last displayed rules');
    await scriptFrame.evaluate(() => { window.failScheduleRead = false; });
    await frame.locator('#scheduleReload').click();
    await frame.locator('#scheduleStatus').waitFor({ state: 'hidden' });
    await card.getByRole('button', { name: '删除', exact: true }).click();
    await frame.locator('#confirmNo').click(); assert.equal(await frame.locator('.schedule-row').count(), 1);
    await card.getByRole('button', { name: '删除', exact: true }).click();
    await frame.locator('#confirmYes').click();
    await frame.locator('#scheduleList').getByRole('heading', { name: '还没有定时规则' }).waitFor();
    await frame.locator('#showChannels').click();
    assert.equal(await frame.locator('#schedulesWorkspace').isVisible(), false);
    assert.equal(await frame.locator('#channelsWorkspace').isVisible(), true);
    assert.equal(await scriptFrame.evaluate(() => calls.filter(call => call.route === 'accounts/enabled').length), 0,
      'Schedule management must not execute channel changes in the browser');
    assert.deepEqual(errors, []);
    console.log('Schedules UI passed: compact rules and channel actions, search/status filters, persistent result details, CRUD, Cron preview/timezone, validation, failure recovery, missing channels, mobile, dark mode and navigation.');
  } finally { await browser.close(); await new Promise(resolve => server.close(resolve)); }
})().catch(error => { console.error(error); process.exitCode = 1; });
