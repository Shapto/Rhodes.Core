// Rhodes Triggers page: the triggers that wake Closure, an editor built from each kind's fields, who is taking wakes
// (Closure B on haven or the laptop), what fired lately, and the scripts in Data/triggers.
// Needs rhodes-common.js loaded first (addElement, readErrorText, showDialog, showNotice, formatAge, startModelStatusPolling).
'use strict';

const enginesRefreshMilliseconds = 5000;
const listRefreshMilliseconds = 30000;
const actionLabels = { wake: 'WAKES HER', card: 'CARD', log: 'LOG' };
const stateLabels = { ok: 'OK', bad: 'FIRING', error: 'CHECK FAILED' };
const outcomeLabels = { queued: 'waiting for her', running: 'she is on it', done: 'she handled it', failed: 'wake failed', merged: 'added to a waiting wake', card: 'card left', logged: 'logged', dropped: 'dropped (waited a day)', none: '' };

const triggerListElement = document.getElementById('triggerList');
const editorPanel = document.getElementById('editorPanel');
const kindSelect = document.getElementById('kindSelect');
const settingsFieldsElement = document.getElementById('settingsFields');
const scriptEditor = document.getElementById('scriptEditor');

let kindsByName = new Map();
let triggers = [];
let editingTriggerId = null;
let editingScriptName = null;

// ---------- helpers ----------

async function fetchJson(url, options) {
    const response = await fetch(url, options);
    if (!response.ok) throw new Error(await readErrorText(response));
    const responseText = await response.text();
    return responseText ? JSON.parse(responseText) : null;
}

function describeSchedule(trigger) {
    if (['schedule', 'journal', 'memory_tidy'].includes(trigger.kind) && trigger.settings.time) return 'daily at ' + trigger.settings.time;
    return trigger.intervalMinutes % 60 === 0 && trigger.intervalMinutes >= 60 ? 'every ' + trigger.intervalMinutes / 60 + ' h' : 'every ' + trigger.intervalMinutes + ' min';
}

function showEditorMessage(text, isError) {
    const messageElement = document.getElementById('editorMessage');
    messageElement.hidden = !text;
    messageElement.textContent = text || '';
    messageElement.classList.toggle('error', Boolean(isError));
}

// ---------- the list ----------

function createTriggerRow(trigger) {
    const rowElement = document.createElement('article');
    rowElement.className = 'trigger-row-item' + (trigger.enabled ? '' : ' disabled');
    rowElement.dataset.state = trigger.lastState || 'never';
    rowElement.setAttribute('role', 'listitem');

    const topLine = addElement(rowElement, 'div', 'memory-top');
    addElement(topLine, 'span', 'trigger-dot', '●');
    addElement(topLine, 'span', 'trigger-name', trigger.name);
    const kind = kindsByName.get(trigger.kind);
    addElement(topLine, 'span', 'type-badge', kind ? kind.kind : trigger.kind);
    addElement(topLine, 'span', 'type-badge trigger-action', actionLabels[trigger.action] || trigger.action);
    addElement(topLine, 'span', 'mono trigger-meta', describeSchedule(trigger));

    const stateText = !trigger.enabled ? 'off' : trigger.lastCheckedAt ? (stateLabels[trigger.lastState] || 'checked') + ' · ' + formatAge(trigger.lastCheckedAt) : 'not checked yet';
    const firedText = trigger.lastFiredAt ? ' · fired ' + formatAge(trigger.lastFiredAt) : '';
    addElement(rowElement, 'div', 'mono trigger-meta', stateText + firedText);
    if (trigger.lastText) {
        const textElement = addElement(rowElement, 'p', 'memory-content clamped trigger-text', trigger.lastText);
        textElement.title = trigger.lastText;
    }

    const actionsLine = addElement(rowElement, 'div', 'memory-actions');
    const editButton = addElement(actionsLine, 'button', 'turn-action', 'EDIT');
    editButton.type = 'button';
    editButton.addEventListener('click', () => openEditor(trigger));
    const toggleButton = addElement(actionsLine, 'button', 'turn-action', trigger.enabled ? 'TURN OFF' : 'TURN ON');
    toggleButton.type = 'button';
    toggleButton.addEventListener('click', () => setEnabled(trigger, !trigger.enabled));
    const checkButton = addElement(actionsLine, 'button', 'turn-action', 'CHECK NOW');
    checkButton.type = 'button';
    checkButton.addEventListener('click', () => checkTrigger(trigger.id, checkButton));
    return rowElement;
}

async function loadTriggers() {
    try {
        triggers = await fetchJson('/triggers');
    } catch (loadError) {
        triggerListElement.replaceChildren();
        addElement(triggerListElement, 'span', 'readout-empty', "couldn't load the triggers: " + loadError.message);
        return;
    }

    const listFragment = document.createDocumentFragment();
    for (const trigger of triggers) listFragment.appendChild(createTriggerRow(trigger));
    if (triggers.length === 0) addElement(listFragment, 'span', 'readout-empty', 'no triggers yet · NEW TRIGGER makes one');
    triggerListElement.replaceChildren(listFragment);
    const firingCount = triggers.filter(trigger => trigger.enabled && trigger.lastState === 'bad').length;
    document.getElementById('listNote').textContent = triggers.filter(trigger => trigger.enabled).length + ' on' + (firingCount > 0 ? ' · ' + firingCount + ' firing' : '');
}

async function setEnabled(trigger, enabled) {
    try {
        await fetchJson('/triggers/' + trigger.id, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(toInput(trigger, { enabled })) });
    } catch (saveError) {
        await showNotice("COULDN'T SAVE", saveError.message);
    }
    loadTriggers();
}

function toInput(trigger, changes) {
    return Object.assign({
        name: trigger.name,
        enabled: trigger.enabled,
        kind: trigger.kind,
        settings: trigger.settings,
        intervalMinutes: trigger.intervalMinutes,
        checkOnWake: trigger.checkOnWake,
        action: trigger.action,
        prompt: trigger.prompt,
    }, changes);
}

async function checkTrigger(triggerId, button) {
    const buttonText = button.textContent;
    button.disabled = true;
    button.textContent = 'CHECKING…';
    try {
        const report = await fetchJson('/triggers/' + triggerId + '/check', { method: 'POST' });
        const firedText = report.fired ? (report.outcome === 'queued' ? 'Fired: she has been woken (or will be as soon as an engine is free).' : 'Fired: ' + (outcomeLabels[report.outcome] || report.outcome) + '.') : 'Didn\'t fire.';
        await showDialog({ title: (stateLabels[report.state] || report.state).toUpperCase() + ' · ' + report.name, message: firedText, detail: report.text, confirmText: 'OK' });
    } catch (checkError) {
        await showNotice("COULDN'T CHECK", checkError.message);
    } finally {
        button.disabled = false;
        button.textContent = buttonText;
        loadTriggers();
        loadFired();
        refreshEngines();
    }
}

// ---------- the editor ----------

function fillKindSelect() {
    kindSelect.replaceChildren();
    for (const kind of kindsByName.values()) {
        const optionElement = addElement(kindSelect, 'option', null, kind.title);
        optionElement.value = kind.kind;
    }
}

function buildSettingsFields(kindName, settings) {
    settingsFieldsElement.replaceChildren();
    const kind = kindsByName.get(kindName);
    document.getElementById('kindDescription').textContent = kind ? kind.description : '';
    if (!kind) return;
    for (const field of kind.fields) {
        const fieldElement = addElement(settingsFieldsElement, 'label', 'trigger-field');
        addElement(fieldElement, 'span', 'setting-key mono', field.label.toUpperCase());
        let inputElement;
        if (field.type === 'select') {
            inputElement = addElement(fieldElement, 'select', 'memory-sort');
            for (const optionValue of field.options || []) {
                const optionElement = addElement(inputElement, 'option', null, optionValue);
                optionElement.value = optionValue;
            }
        } else if (field.type === 'textarea') {
            inputElement = addElement(fieldElement, 'textarea', 'trigger-prompt');
            inputElement.rows = 4;
        } else {
            inputElement = addElement(fieldElement, 'input', 'memory-search');
            inputElement.type = field.type === 'number' ? 'number' : 'text';
            if (field.type === 'number') inputElement.step = 'any';
        }
        inputElement.dataset.settingName = field.name;
        const savedValue = settings && settings[field.name] !== undefined && settings[field.name] !== null ? String(settings[field.name]) : field.default;
        inputElement.value = savedValue;
        if (field.help) addElement(fieldElement, 'span', 'trigger-help', field.help);
    }
}

function readSettings() {
    const settings = {};
    for (const inputElement of settingsFieldsElement.querySelectorAll('[data-setting-name]')) {
        settings[inputElement.dataset.settingName] = inputElement.value.trim();
    }
    return settings;
}

// The memory tidy does its own work when it fires: no action to pick and no prompt for Closure.
const kindsWithoutAction = new Set(['memory_tidy']);

function updatePromptVisibility() {
    const hasAction = !kindsWithoutAction.has(kindSelect.value);
    document.getElementById('actionSelect').closest('.trigger-field').hidden = !hasAction;
    document.getElementById('promptField').hidden = !hasAction || document.getElementById('actionSelect').value !== 'wake';
    document.getElementById('wakeButton').hidden = !hasAction || editingTriggerId === null || document.getElementById('actionSelect').value !== 'wake';
}

function openEditor(trigger) {
    editingTriggerId = trigger ? trigger.id : null;
    const kindName = trigger ? trigger.kind : kindSelect.options[0] ? kindSelect.options[0].value : '';
    document.getElementById('editorHeading').textContent = trigger ? 'EDIT · ' + trigger.name.toUpperCase() : 'NEW TRIGGER';
    document.getElementById('editorNote').textContent = trigger ? 'made ' + formatAge(trigger.createdAt) : '';
    document.getElementById('nameInput').value = trigger ? trigger.name : '';
    kindSelect.value = kindName;
    buildSettingsFields(kindName, trigger ? trigger.settings : null);
    const kind = kindsByName.get(kindName);
    document.getElementById('intervalInput').value = trigger ? trigger.intervalMinutes : kind ? kind.defaultIntervalMinutes : 15;
    document.getElementById('onWakeInput').checked = trigger ? trigger.checkOnWake : true;
    document.getElementById('actionSelect').value = trigger ? trigger.action : 'wake';
    document.getElementById('promptInput').value = trigger ? trigger.prompt : '';
    document.getElementById('enabledInput').checked = trigger ? trigger.enabled : true;
    document.getElementById('checkButton').hidden = !trigger;
    document.getElementById('deleteButton').hidden = !trigger;
    showEditorMessage('');
    updatePromptVisibility();
    editorPanel.hidden = false;
    editorPanel.scrollIntoView({ behavior: 'smooth', block: 'start' });
    document.getElementById('nameInput').focus();
}

function readEditor() {
    return {
        name: document.getElementById('nameInput').value.trim(),
        enabled: document.getElementById('enabledInput').checked,
        kind: kindSelect.value,
        settings: readSettings(),
        intervalMinutes: parseInt(document.getElementById('intervalInput').value, 10) || 15,
        checkOnWake: document.getElementById('onWakeInput').checked,
        action: document.getElementById('actionSelect').value,
        prompt: document.getElementById('promptInput').value.trim(),
    };
}

async function saveEditor() {
    const triggerInput = readEditor();
    if (!triggerInput.name) {
        showEditorMessage('Give it a name first.', true);
        return false;
    }
    try {
        if (editingTriggerId === null) {
            const created = await fetchJson('/triggers', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(triggerInput) });
            editingTriggerId = created.id;
        } else {
            await fetchJson('/triggers/' + editingTriggerId, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(triggerInput) });
        }
    } catch (saveError) {
        showEditorMessage("Couldn't save: " + saveError.message, true);
        return false;
    }
    showEditorMessage('Saved. It runs on its next check (or press CHECK NOW).');
    document.getElementById('editorHeading').textContent = 'EDIT · ' + triggerInput.name.toUpperCase();
    document.getElementById('checkButton').hidden = false;
    document.getElementById('deleteButton').hidden = false;
    updatePromptVisibility();
    await loadTriggers();
    return true;
}

async function deleteEditingTrigger() {
    if (editingTriggerId === null) return;
    const confirmed = await showDialog({ title: 'DELETE THIS TRIGGER?', message: 'Its log goes too. A wake it already queued is dropped.', confirmText: 'DELETE', cancelText: 'CANCEL', danger: true });
    if (!confirmed) return;
    try {
        await fetchJson('/triggers/' + editingTriggerId, { method: 'DELETE' });
    } catch (deleteError) {
        await showNotice("COULDN'T DELETE", deleteError.message);
        return;
    }
    editorPanel.hidden = true;
    editingTriggerId = null;
    loadTriggers();
}

async function wakeWithEditingTrigger() {
    if (editingTriggerId === null) return;
    try {
        await fetchJson('/triggers/' + editingTriggerId + '/wake', { method: 'POST' });
        showEditorMessage('Queued: she gets the last finding and this prompt. The result shows on the home page under WHILE YOU WERE AWAY.');
    } catch (wakeError) {
        showEditorMessage("Couldn't wake her: " + wakeError.message, true);
    }
    refreshEngines();
    loadFired();
}

kindSelect.addEventListener('change', () => {
    buildSettingsFields(kindSelect.value, null);
    const kind = kindsByName.get(kindSelect.value);
    if (kind) document.getElementById('intervalInput').value = kind.defaultIntervalMinutes;
    updatePromptVisibility();
});
document.getElementById('actionSelect').addEventListener('change', updatePromptVisibility);
document.getElementById('newTriggerButton').addEventListener('click', () => openEditor(null));
document.getElementById('saveButton').addEventListener('click', saveEditor);
document.getElementById('closeButton').addEventListener('click', () => { editorPanel.hidden = true; });
document.getElementById('deleteButton').addEventListener('click', deleteEditingTrigger);
document.getElementById('wakeButton').addEventListener('click', wakeWithEditingTrigger);
document.getElementById('checkButton').addEventListener('click', async clickEvent => {
    // Unsaved changes would make the check run the old settings: save first.
    if (await saveEditor()) checkTrigger(editingTriggerId, clickEvent.currentTarget);
});
document.getElementById('checkAllButton').addEventListener('click', async clickEvent => {
    const button = clickEvent.currentTarget;
    button.disabled = true;
    button.textContent = 'CHECKING…';
    try {
        const result = await fetchJson('/heartbeat/run', { method: 'POST' });
        await showNotice('CHECKED ' + result.checked, result.fired === 0 ? 'Nothing fired.' : result.fired + (result.fired === 1 ? ' trigger fired.' : ' triggers fired.'));
    } catch (checkError) {
        await showNotice("COULDN'T CHECK", checkError.message);
    } finally {
        button.disabled = false;
        button.textContent = 'CHECK ALL NOW';
        loadTriggers();
        loadFired();
        refreshEngines();
    }
});

// ---------- engines and fired ----------

async function refreshEngines() {
    const statusElement = document.getElementById('engineStatus');
    let engineStatus;
    try {
        engineStatus = await fetchJson('/triggers/engines');
    } catch {
        statusElement.replaceChildren();
        addElement(statusElement, 'dt', null, "can't reach the core");
        return;
    }

    const havenText = engineStatus.haven.state + (engineStatus.haven.detail ? ' · ' + engineStatus.haven.detail : '');
    const rows = [
        ['closure b · haven', havenText, engineStatus.haven.state === 'online' ? 'good' : 'muted'],
        ['closure a · laptop', engineStatus.laptopModelState, engineStatus.laptopModelState === 'online' ? 'good' : 'muted'],
        ['awake now', engineStatus.runningWake ? engineStatus.runningWake + ' (on ' + engineStatus.runningOn + ')' : 'no', engineStatus.runningWake ? 'good' : 'muted'],
        ['waiting', engineStatus.queuedWakes + (engineStatus.waitingFor ? ' · ' + engineStatus.waitingFor : ''), engineStatus.queuedWakes > 0 ? 'warning' : 'muted'],
    ];
    const statusFragment = document.createDocumentFragment();
    for (const [label, value, tone] of rows) {
        addElement(statusFragment, 'dt', null, label);
        addElement(statusFragment, 'dd', 'engine-' + tone, value);
    }
    statusElement.replaceChildren(statusFragment);
}

async function loadFired() {
    const firedListElement = document.getElementById('firedList');
    let runs;
    try {
        runs = await fetchJson('/triggers/runs?limit=15&fired=true');
    } catch (loadError) {
        firedListElement.replaceChildren();
        addElement(firedListElement, 'span', 'readout-empty', "couldn't load: " + loadError.message);
        return;
    }

    const firedFragment = document.createDocumentFragment();
    for (const run of runs) {
        const rowElement = addElement(firedFragment, 'div', 'fired-row');
        const topLine = addElement(rowElement, 'div', 'memory-top');
        addElement(topLine, 'span', 'trigger-name', run.triggerName);
        addElement(topLine, 'span', 'mono trigger-meta', formatAge(run.checkedAt));
        const outcomeText = (outcomeLabels[run.outcome] || run.outcome) + (run.engine ? ' · on ' + run.engine : '');
        if (outcomeText) addElement(rowElement, 'div', 'mono trigger-meta', outcomeText);
        const textElement = addElement(rowElement, 'p', 'memory-content clamped trigger-text', run.text);
        textElement.title = run.text;
    }
    if (runs.length === 0) addElement(firedFragment, 'span', 'readout-empty', 'nothing has fired yet');
    firedListElement.replaceChildren(firedFragment);
}

// ---------- scripts ----------

async function loadScripts() {
    const scriptListElement = document.getElementById('scriptList');
    let scripts;
    try {
        scripts = await fetchJson('/triggers/scripts');
    } catch (loadError) {
        scriptListElement.replaceChildren();
        addElement(scriptListElement, 'span', 'readout-empty', "couldn't load: " + loadError.message);
        return;
    }

    scriptListElement.replaceChildren();
    for (const script of scripts) {
        const scriptButton = addElement(scriptListElement, 'button', 'script-item mono', script.name);
        scriptButton.type = 'button';
        scriptButton.title = script.size.toLocaleString() + ' bytes · changed ' + formatAge(script.modified);
        scriptButton.addEventListener('click', () => openScript(script.name));
    }
    if (scripts.length === 0) addElement(scriptListElement, 'span', 'readout-empty', 'no scripts yet');
}

async function openScript(scriptName) {
    let scriptText = '';
    try {
        const response = await fetch('/triggers/scripts/' + encodeURIComponent(scriptName));
        if (response.ok) scriptText = await response.text();
        else if (response.status !== 404) throw new Error(await readErrorText(response));
    } catch (openError) {
        await showNotice("COULDN'T OPEN", openError.message);
        return;
    }
    editingScriptName = scriptName;
    document.getElementById('scriptName').textContent = 'DATA/TRIGGERS/' + scriptName.toUpperCase();
    document.getElementById('scriptText').value = scriptText;
    scriptEditor.hidden = false;
    document.getElementById('scriptText').focus();
}

document.getElementById('newScriptButton').addEventListener('click', () => {
    const scriptName = document.getElementById('newScriptInput').value.trim();
    if (!/^[A-Za-z0-9][A-Za-z0-9._-]{0,80}$/.test(scriptName)) {
        showNotice('PICK A FILE NAME', 'Letters, digits, dots, dashes and underscores, like check-backups.sh or watch-forgejo.py.');
        return;
    }
    const starterText = scriptName.endsWith('.py')
        ? 'import json\n\n# Print one JSON line at the end: fire tells Rhodes whether something is wrong.\nprint(json.dumps({"fire": False, "text": "all fine"}))\n'
        : '#!/usr/bin/env bash\nset -euo pipefail\n\n# Print one JSON line at the end: fire tells Rhodes whether something is wrong.\necho \'{"fire": false, "text": "all fine"}\'\n';
    openScript(scriptName).then(() => {
        if (!document.getElementById('scriptText').value) document.getElementById('scriptText').value = starterText;
    });
    document.getElementById('newScriptInput').value = '';
});
document.getElementById('scriptSaveButton').addEventListener('click', async () => {
    try {
        await fetchJson('/triggers/scripts/' + encodeURIComponent(editingScriptName), { method: 'PUT', headers: { 'Content-Type': 'text/plain' }, body: document.getElementById('scriptText').value });
        document.getElementById('scriptName').textContent = 'DATA/TRIGGERS/' + editingScriptName.toUpperCase() + ' · SAVED';
    } catch (saveError) {
        await showNotice("COULDN'T SAVE", saveError.message);
    }
    loadScripts();
});
document.getElementById('scriptCloseButton').addEventListener('click', () => { scriptEditor.hidden = true; });
document.getElementById('scriptDeleteButton').addEventListener('click', async () => {
    const confirmed = await showDialog({ title: 'DELETE ' + editingScriptName.toUpperCase() + '?', message: 'A trigger that uses it will fail its checks until you point it at another script.', confirmText: 'DELETE', cancelText: 'CANCEL', danger: true });
    if (!confirmed) return;
    try {
        await fetchJson('/triggers/scripts/' + encodeURIComponent(editingScriptName), { method: 'DELETE' });
    } catch (deleteError) {
        await showNotice("COULDN'T DELETE", deleteError.message);
        return;
    }
    scriptEditor.hidden = true;
    loadScripts();
});

// ---------- start ----------

(async () => {
    try {
        const kinds = await fetchJson('/triggers/kinds');
        kindsByName = new Map(kinds.map(kind => [kind.kind, kind]));
        fillKindSelect();
    } catch (loadError) {
        await showNotice("COULDN'T LOAD THE KINDS", loadError.message);
    }
    await Promise.all([loadTriggers(), loadFired(), loadScripts(), refreshEngines()]);
    setInterval(refreshEngines, enginesRefreshMilliseconds);
    setInterval(() => { loadTriggers(); loadFired(); }, listRefreshMilliseconds);
})();

startModelStatusPolling(modelStatus => {
    const modelChip = document.getElementById('modelChip');
    modelChip.dataset.state = modelStatus.state;
    modelChip.textContent = describeModelChip(modelStatus.state, modelStatus.tokensPerSecond);
    modelChip.title = modelStatus.detail || '';
});
