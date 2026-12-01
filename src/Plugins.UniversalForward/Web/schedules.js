  let scheduleRules = [], scheduleChannels = [], scheduleBusy = false, scheduleLoading = false;
  let scheduleLoadEpoch = 0, schedulePreviewEpoch = 0, schedulePreviewTimer, scheduleEditId = null;
  let scheduleServerTime = 0;
  const scheduleEnableIds = new Set(), scheduleDisableIds = new Set(), scheduleExpandedRuns = new Set();
  const scheduleDialog = $('scheduleEditor');
  const scheduleDate = value => value ? new Intl.DateTimeFormat('zh-CN', {
    timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
  }).format(new Date(value)) : '—';
  const scheduleChannelName = id => scheduleChannels.find(channel => channel.id === id)?.label || `已删除渠道（${id}）`;
  const scheduleRunLabels = { running: '执行中／待恢复', completed: '已完成', partial: '部分完成', failed: '执行失败', skipped: '已跳过' };

  function updateScheduleBusy() {
    $('scheduleReload').disabled = scheduleBusy || scheduleLoading;
    $('scheduleAdd').disabled = scheduleBusy || scheduleLoading;
    $('scheduleList').setAttribute('aria-busy', String(scheduleLoading));
    for (const control of $('scheduleList').querySelectorAll('button')) control.disabled = scheduleBusy || scheduleLoading;
    for (const control of $('scheduleForm').querySelectorAll('input, button')) control.disabled = scheduleBusy;
    $('scheduleEditorClose').disabled = scheduleBusy;
    for (const input of $('scheduleForm').querySelectorAll('[data-schedule-channel]')) {
      const opposite = input.dataset.scheduleAction === 'enable' ? scheduleDisableIds : scheduleEnableIds;
      input.disabled = scheduleBusy || opposite.has(input.dataset.scheduleChannel);
    }
  }

  function renderSchedules() {
    const root = $('scheduleList'); root.replaceChildren();
    $('scheduleCount').textContent = scheduleRules.length;
    const query = $('scheduleFilter').value.trim().toLowerCase(), state = $('scheduleStateFilter').value;
    const rules = scheduleRules.filter(rule => (state === 'all' || rule.enabled === (state === 'enabled'))
      && [rule.name, rule.cron, ...rule.enableChannelIds.map(scheduleChannelName), ...rule.disableChannelIds.map(scheduleChannelName)]
        .some(value => value.toLowerCase().includes(query)));
    const enabledCount = scheduleRules.filter(rule => rule.enabled).length;
    $('scheduleResult').textContent = query || state !== 'all' ? `显示 ${rules.length} / ${scheduleRules.length} 条`
      : `已启用 ${enabledCount} · 已暂停 ${scheduleRules.length - enabledCount}`;
    if (!rules.length) {
      const empty = el('div', undefined, 'empty');
      empty.append(icon('clock'), el('h3', scheduleRules.length ? '没有匹配的规则' : '还没有定时规则'),
        el('p', scheduleRules.length ? '试试其他名称、渠道或状态。' : '设置时间，自动启用或禁用指定渠道。'));
      empty.append(scheduleRules.length ? button('清空筛选', () => {
        $('scheduleFilter').value = ''; $('scheduleStateFilter').value = 'all'; renderSchedules();
      }) : button('添加规则', () => editSchedule(), 'primary'));
      root.append(empty); updateScheduleBusy(); return;
    }
    for (const [index, rule] of rules.entries()) {
      const row = el('article', undefined, 'schedule-row'); row.dataset.ruleId = rule.id;
      const identity = el('div', undefined, 'schedule-identity'), heading = el('div', undefined, 'schedule-rule-heading');
      const title = el('h2'); title.append(button(rule.name, () => editSchedule(rule), 'channel-name-button'));
      heading.append(title, el('span', rule.enabled ? '已启用' : '已暂停', 'badge' + (rule.enabled ? '' : ' off')));
      identity.append(heading, el('code', rule.cron));
      const timing = el('div', undefined, 'schedule-timing');
      const due = rule.nextRunAtUtc && Date.parse(rule.nextRunAtUtc) <= scheduleServerTime;
      timing.append(el('span', '下次执行', 'schedule-cell-label'));
      if (rule.enabled && rule.nextRunAtUtc) {
        const next = el('time', scheduleDate(rule.nextRunAtUtc)); next.dateTime = rule.nextRunAtUtc;
        timing.append(next, el('span', due ? '待补执行' : '按规则执行', due ? 'schedule-run-error' : 'muted'));
      } else timing.append(el('span', '—'), el('span', rule.enabled ? '暂无执行时间' : '暂停期间不执行', 'muted'));
      const targets = el('div', undefined, 'schedule-targets');
      for (const [label, ids, kind] of [['启用', rule.enableChannelIds, 'enable'], ['禁用', rule.disableChannelIds, 'disable']]) {
        const line = el('div', undefined, 'schedule-target-line');
        const names = el('span', ids.map(scheduleChannelName).join('、') || '—', 'schedule-target-names');
        names.title = names.textContent;
        line.append(el('span', label, 'schedule-action-label ' + kind), names); targets.append(line);
      }
      const result = el('div', undefined, 'schedule-last-run');
      result.append(el('span', '最近执行', 'schedule-cell-label'));
      let runDetail;
      if (rule.lastRun) {
        const run = rule.lastRun, isError = ['partial', 'failed'].includes(run.status);
        runDetail = el('div', undefined, 'schedule-run-detail'); runDetail.id = 'schedule-run-' + index;
        runDetail.hidden = !scheduleExpandedRuns.has(rule.id);
        const toggleRun = button('', () => {
          runDetail.hidden = !runDetail.hidden;
          if (runDetail.hidden) scheduleExpandedRuns.delete(rule.id); else scheduleExpandedRuns.add(rule.id);
          toggleRun.setAttribute('aria-expanded', String(!runDetail.hidden));
        }, 'schedule-run-toggle');
        toggleRun.setAttribute('aria-controls', runDetail.id);
        toggleRun.setAttribute('aria-expanded', String(!runDetail.hidden));
        toggleRun.title = '查看执行详情';
        const status = el('span', undefined, 'schedule-run-status');
        status.append(el('span', scheduleRunLabels[run.status] || run.status, 'console-badge '
          + (isError ? 'is-error' : run.status === 'completed' ? 'is-success' : run.status === 'running' ? 'is-active' : 'is-neutral')), icon('chevron-down'));
        const at = el('time', scheduleDate(run.scheduledAtUtc), 'muted'); at.dateTime = run.scheduledAtUtc;
        toggleRun.append(status, at); result.append(toggleRun);
        runDetail.append(el('p', run.message));
        const list = el('ul');
        for (const action of run.actions || []) list.append(el('li', `${scheduleChannelName(action.channelId)} · ${action.enabled ? '启用' : '禁用'}：${action.message}`));
        if (list.childElementCount) runDetail.append(list);
      } else result.append(el('span', '尚未执行', 'muted'));
      const actions = el('div', undefined, 'actions schedule-actions');
      const edit = button('编辑', () => editSchedule(rule)); edit.prepend(icon('edit'));
      const toggle = button(rule.enabled ? '暂停' : '启用', () => mutateSchedule('schedules/enabled', { id: rule.id, enabled: !rule.enabled }));
      const remove = button('', async () => {
        if (await ask(`删除规则“${rule.name}”？渠道当前状态保持不变。`, '删除定时规则'))
          await mutateSchedule('schedules/delete', { id: rule.id });
      }, 'icon-button danger');
      remove.append(icon('trash')); remove.setAttribute('aria-label', '删除'); remove.title = '删除规则';
      actions.append(edit, toggle, remove); row.append(identity, timing, targets, result, actions);
      if (rule.missingChannelIds?.length) {
        const warning = el('p', undefined, 'schedule-rule-alert');
        warning.append(icon('info'), el('span', '引用的渠道已删除，本组不会执行，请编辑规则。')); row.append(warning);
      }
      if (runDetail) row.append(runDetail);
      root.append(row);
    }
    updateScheduleBusy();
  }

  async function loadSchedules(quiet = false) {
    const epoch = ++scheduleLoadEpoch;
    scheduleLoading = true; updateScheduleBusy();
    if (!quiet) feedback('scheduleStatus', '正在读取定时规则…');
    try {
      const data = await api('GET', 'schedules');
      if (epoch !== scheduleLoadEpoch) return false;
      scheduleRules = data.rules || []; scheduleChannels = data.channels || [];
      for (const id of scheduleExpandedRuns) if (!scheduleRules.some(rule => rule.id === id)) scheduleExpandedRuns.delete(id);
      scheduleServerTime = Date.parse(data.serverTimeUtc) || Date.now();
      renderSchedules();
      $('scheduleCheckStatus').textContent = data.checkedAtUtc ? '上次检查 ' + scheduleDate(data.checkedAtUtc) : '等待首次检查';
      feedback('scheduleStatus', data.error || '', !!data.error);
      return true;
    } catch (error) {
      if (epoch === scheduleLoadEpoch) feedback('scheduleStatus', error.message, true);
      return false;
    } finally { if (epoch === scheduleLoadEpoch) { scheduleLoading = false; updateScheduleBusy(); } }
  }

  async function mutateSchedule(route, body) {
    if (scheduleBusy) return;
    scheduleBusy = true; updateScheduleBusy();
    try {
      await api('POST', route, body);
      await loadSchedules();
    } catch (error) { feedback('scheduleStatus', error.message, true); }
    finally { scheduleBusy = false; updateScheduleBusy(); }
  }

  function renderScheduleChoices() {
    const query = $('scheduleChannelSearch').value.trim().toLowerCase();
    const missing = [...new Set([...scheduleEnableIds, ...scheduleDisableIds])]
      .filter(id => !scheduleChannels.some(channel => channel.id === id)).map(id => ({ id, label: scheduleChannelName(id), missing: true }));
    const channels = [...scheduleChannels, ...missing].filter(channel => channel.label.toLowerCase().includes(query));
    const root = $('scheduleChoices'); root.replaceChildren();
    if (!channels.length) {
      const row = el('tr'), cell = el('td', '没有匹配的渠道', 'schedule-choice-empty');
      cell.colSpan = 3; row.append(cell); root.append(row);
    }
    for (const channel of channels) {
      const row = el('tr', undefined, 'schedule-choice'); row.dataset.channelId = channel.id;
      const identity = el('td'), name = el('div', undefined, 'schedule-choice-identity');
      name.append(el('span', channel.label, channel.missing ? 'schedule-run-error' : undefined),
        el('span', channel.missing ? '已删除' : channel.enabled ? '当前启用' : '当前禁用', 'schedule-choice-state muted'));
      identity.append(name); row.append(identity);
      for (const [kind, selected] of [['enable', scheduleEnableIds], ['disable', scheduleDisableIds]]) {
        const cell = el('td'), label = el('label', undefined, 'schedule-choice-check'), input = el('input');
        input.type = 'checkbox'; input.checked = selected.has(channel.id);
        input.dataset.scheduleChannel = channel.id; input.dataset.scheduleAction = kind;
        input.setAttribute('aria-label', `${kind === 'enable' ? '启用' : '禁用'}渠道：${channel.label}`);
        input.addEventListener('change', () => {
          if (input.checked) selected.add(channel.id); else selected.delete(channel.id);
          updateScheduleCounts(); updateScheduleBusy();
        });
        label.append(input); cell.append(label); row.append(cell);
      }
      root.append(row);
    }
    updateScheduleCounts(); updateScheduleBusy();
  }

  function updateScheduleCounts() {
    $('scheduleEnableCount').textContent = scheduleEnableIds.size;
    $('scheduleDisableCount').textContent = scheduleDisableIds.size;
    for (const row of $('scheduleChoices').querySelectorAll('[data-channel-id]'))
      row.classList.toggle('is-selected', scheduleEnableIds.has(row.dataset.channelId) || scheduleDisableIds.has(row.dataset.channelId));
  }

  function editSchedule(rule = null) {
    if (scheduleBusy) return;
    scheduleEditId = rule?.id || null;
    $('scheduleEditorTitle').textContent = rule ? '编辑定时规则' : '添加定时规则';
    $('scheduleName').value = rule?.name || '';
    $('scheduleCron').value = rule?.cron || '0 8 * * *';
    $('scheduleEnabled').checked = rule?.enabled ?? true;
    $('scheduleChannelSearch').value = '';
    scheduleEnableIds.clear(); scheduleDisableIds.clear();
    for (const id of rule?.enableChannelIds || []) scheduleEnableIds.add(id);
    for (const id of rule?.disableChannelIds || []) scheduleDisableIds.add(id);
    feedback('scheduleFormError'); feedback('schedulePreviewStatus');
    $('schedulePreviewDetails').open = false;
    $('scheduleNextRuns').replaceChildren(); renderScheduleChoices();
    scheduleDialog.showModal(); $('scheduleName').focus(); previewSchedule();
  }

  async function previewSchedule() {
    clearTimeout(schedulePreviewTimer);
    const epoch = ++schedulePreviewEpoch, cron = $('scheduleCron').value.trim();
    $('scheduleNextRuns').replaceChildren();
    $('scheduleNextRun').textContent = '计算中…'; feedback('schedulePreviewStatus');
    try {
      const data = await api('POST', 'schedules/preview', { cron });
      if (epoch !== schedulePreviewEpoch || !scheduleDialog.open) return;
      $('scheduleNextRuns').replaceChildren(...data.nextRuns.map(at => el('li', scheduleDate(at))));
      $('scheduleNextRun').textContent = scheduleDate(data.nextRuns[0]);
      feedback('schedulePreviewStatus');
    } catch (error) {
      if (epoch === schedulePreviewEpoch && scheduleDialog.open) {
        $('scheduleNextRun').textContent = '无法计算'; feedback('schedulePreviewStatus', error.message, true);
      }
    }
  }

  $('openSchedules').onclick = () => { closeJournalDetail(); setWorkspacePage('schedules'); loadSchedules(); };
  $('scheduleReload').onclick = () => loadSchedules();
  $('scheduleAdd').onclick = () => editSchedule();
  $('scheduleFilter').oninput = renderSchedules;
  $('scheduleStateFilter').onchange = renderSchedules;
  $('scheduleChannelSearch').oninput = renderScheduleChoices;
  $('schedulePreview').onclick = previewSchedule;
  $('scheduleCron').oninput = () => {
    schedulePreviewEpoch++; clearTimeout(schedulePreviewTimer); $('scheduleNextRuns').replaceChildren();
    $('scheduleNextRun').textContent = '计算中…'; feedback('schedulePreviewStatus');
    schedulePreviewTimer = setTimeout(previewSchedule, 350);
  };
  for (const preset of document.querySelectorAll('[data-schedule-cron]')) preset.onclick = () => {
    $('scheduleCron').value = preset.dataset.scheduleCron; previewSchedule();
  };
  for (const id of ['scheduleEditorClose', 'scheduleCancel']) $(id).onclick = () => { if (!scheduleBusy) scheduleDialog.close(); };
  scheduleDialog.addEventListener('cancel', event => { if (scheduleBusy) event.preventDefault(); });
  scheduleDialog.addEventListener('close', () => { schedulePreviewEpoch++; clearTimeout(schedulePreviewTimer); });
  $('scheduleForm').addEventListener('submit', async event => {
    event.preventDefault(); if (scheduleBusy) return;
    const name = $('scheduleName').value.trim(), cron = $('scheduleCron').value.trim();
    if (!name || !cron) { feedback('scheduleFormError', '请填写规则名称与 Cron 表达式。', true); return; }
    if (!scheduleEnableIds.size && !scheduleDisableIds.size) { feedback('scheduleFormError', '请至少选择一个要启用或禁用的渠道。', true); return; }
    scheduleBusy = true; updateScheduleBusy(); feedback('scheduleFormError');
    try {
      await api('POST', 'schedules/save', { id: scheduleEditId, name, cron, enabled: $('scheduleEnabled').checked,
        enableChannelIds: [...scheduleEnableIds], disableChannelIds: [...scheduleDisableIds] });
      scheduleDialog.close();
      if (await loadSchedules()) feedback('scheduleStatus', $('scheduleEnabled').checked
        ? '规则已保存，从下一个定时点开始生效。' : '规则已保存，当前已暂停。');
    } catch (error) { feedback('scheduleFormError', error.message, true); }
    finally { scheduleBusy = false; updateScheduleBusy(); }
  });
  // 只刷新展示；实际切换由宿主回调执行，页面关闭也不影响任务。
  setInterval(() => {
    if (workspacePage === 'schedules' && !document.hidden && !scheduleBusy && !scheduleLoading && !scheduleDialog.open) loadSchedules(true);
  }, 15000);
