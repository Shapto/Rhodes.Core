// Home page SYSTEM panel: the laptop's vitals as bars and readouts, and the sleep / restart / shut down buttons.
// Needs rhodes-common.js loaded first.
'use strict';

const systemPollMilliseconds = 4000;
const vitalBarsElement = document.getElementById('vitalBars');
const systemReadoutsElement = document.getElementById('systemReadouts');
const systemNoteElement = document.getElementById('systemNote');
const powerMessageElement = document.getElementById('powerMessage');

const powerActions = {
    sleep: { title: 'PUT THE LAPTOP TO SLEEP?', message: 'Closure and the model stop answering until it wakes up. Wake it with its power button (or Wake-on-LAN, if it supports it).', confirmText: 'SLEEP', doneText: 'going to sleep…' },
    reboot: { title: 'RESTART THE LAPTOP?', message: 'Anything running on it stops. Rhodes only comes back by itself if it starts on login.', confirmText: 'RESTART', doneText: 'restarting…' },
    poweroff: { title: 'SHUT DOWN THE LAPTOP?', message: "It can't be turned back on from here: someone has to press its power button (or send Wake-on-LAN, if it supports it).", confirmText: 'SHUT DOWN', doneText: 'shutting down…' },
};

function formatBytes(byteCount) {
    if (byteCount === null || byteCount === undefined) return '—';
    const gibibytes = byteCount / 1024 ** 3;
    return gibibytes >= 100 ? gibibytes.toFixed(0) + ' GB' : gibibytes.toFixed(1) + ' GB';
}

function formatUptime(totalSeconds) {
    if (totalSeconds === null || totalSeconds === undefined) return '—';
    const days = Math.floor(totalSeconds / 86400);
    const hours = Math.floor(totalSeconds % 86400 / 3600);
    const minutes = Math.floor(totalSeconds % 3600 / 60);
    return days > 0 ? days + 'd ' + hours + 'h' : hours > 0 ? hours + 'h ' + minutes + 'm' : minutes + 'm';
}

// One labelled bar: fill is 0..100, warnAt turns it amber, the value text sits on the right.
function addVitalBar(label, fillPercent, valueText, warnAt) {
    const barRow = addElement(vitalBarsElement, 'div', 'vital-row');
    addElement(barRow, 'span', 'vital-label mono', label);
    const barTrack = addElement(barRow, 'div', 'vital-track');
    const barFill = addElement(barTrack, 'div', 'vital-fill');
    const clampedPercent = Math.max(0, Math.min(100, fillPercent || 0));
    barFill.style.width = clampedPercent + '%';
    if (warnAt !== null && clampedPercent >= warnAt) barFill.classList.add('warning');
    addElement(barRow, 'span', 'vital-value mono', valueText);
}

function addReadout(label, valueText) {
    addElement(systemReadoutsElement, 'dt', null, label);
    addElement(systemReadoutsElement, 'dd', null, valueText);
}

function showSystemStatus(systemStatus) {
    vitalBarsElement.replaceChildren();
    systemReadoutsElement.replaceChildren();
    systemNoteElement.textContent = systemStatus.machineName + ' · up ' + formatUptime(systemStatus.uptimeSeconds);

    if (systemStatus.processorPercent !== null) {
        addVitalBar('CPU', systemStatus.processorPercent, systemStatus.processorPercent.toFixed(0) + '%', 90);
    }

    if (systemStatus.memoryTotalBytes) {
        const memoryPercent = 100 * systemStatus.memoryUsedBytes / systemStatus.memoryTotalBytes;
        addVitalBar('RAM', memoryPercent, formatBytes(systemStatus.memoryUsedBytes) + ' / ' + formatBytes(systemStatus.memoryTotalBytes), 90);
    }

    for (const graphicsCard of systemStatus.graphicsCards) {
        if (graphicsCard.memoryTotalMegabytes) {
            const videoMemoryPercent = 100 * graphicsCard.memoryUsedMegabytes / graphicsCard.memoryTotalMegabytes;
            const videoMemoryText = (graphicsCard.memoryUsedMegabytes / 1024).toFixed(1) + ' / ' + (graphicsCard.memoryTotalMegabytes / 1024).toFixed(1) + ' GB';
            addVitalBar('VRAM', videoMemoryPercent, videoMemoryText, 97);
        }

        if (graphicsCard.utilizationPercent !== null) {
            addVitalBar('GPU', graphicsCard.utilizationPercent, graphicsCard.utilizationPercent.toFixed(0) + '%', null);
        }
    }

    if (systemStatus.diskTotalBytes) {
        const diskUsedPercent = 100 * (systemStatus.diskTotalBytes - systemStatus.diskFreeBytes) / systemStatus.diskTotalBytes;
        addVitalBar('DISK', diskUsedPercent, formatBytes(systemStatus.diskFreeBytes) + ' free', 90);
    }

    if (systemStatus.battery) {
        const batteryText = systemStatus.battery.percent.toFixed(0) + '% · ' + systemStatus.battery.state.toLowerCase();
        addVitalBar('BATT', systemStatus.battery.percent, batteryText, null);
        if (systemStatus.battery.state === 'Discharging' && systemStatus.battery.percent <= 20) {
            vitalBarsElement.lastElementChild.querySelector('.vital-fill').classList.add('warning');
        }
    }

    if (systemStatus.processorTemperatureCelsius !== null) addReadout('cpu temp', systemStatus.processorTemperatureCelsius.toFixed(0) + ' °C');
    for (const graphicsCard of systemStatus.graphicsCards) {
        if (graphicsCard.temperatureCelsius !== null) addReadout('gpu temp', graphicsCard.temperatureCelsius.toFixed(0) + ' °C');
        if (graphicsCard.powerWatts !== null) addReadout('gpu power', graphicsCard.powerWatts.toFixed(0) + ' W');
    }

    if (systemStatus.graphicsCards.length === 0) addReadout('gpu', 'nvidia-smi gave nothing');

    if (systemStatus.lastPowerError) {
        powerMessageElement.hidden = false;
        powerMessageElement.classList.add('error');
        powerMessageElement.textContent = systemStatus.lastPowerError;
    }
}

async function pollSystemStatus() {
    if (document.visibilityState !== 'visible') return;
    try {
        const response = await fetch('/system/status', { cache: 'no-store', signal: AbortSignal.timeout(6000) });
        if (!response.ok) throw new Error(await readErrorText(response));
        showSystemStatus(await response.json());
    } catch {
        systemNoteElement.textContent = 'no answer from the laptop';
    }
}

async function requestPower(powerAction) {
    const actionTexts = powerActions[powerAction];
    const confirmed = await showDialog({ title: actionTexts.title, message: actionTexts.message, confirmText: actionTexts.confirmText, cancelText: 'CANCEL', danger: true });
    if (!confirmed) return;

    powerMessageElement.hidden = false;
    powerMessageElement.classList.remove('error');
    try {
        const response = await fetch('/system/power', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ action: powerAction }) });
        if (!response.ok) throw new Error(await readErrorText(response));
        powerMessageElement.textContent = actionTexts.doneText;
    } catch (error) {
        powerMessageElement.classList.add('error');
        powerMessageElement.textContent = error.message;
    }
}

for (const powerButton of document.querySelectorAll('[data-power]')) {
    powerButton.addEventListener('click', () => requestPower(powerButton.dataset.power));
}

pollSystemStatus();
setInterval(pollSystemStatus, systemPollMilliseconds);
document.addEventListener('visibilitychange', pollSystemStatus);
