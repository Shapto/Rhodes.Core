// Rhodes Files page: browse the allowed folders, preview text and images, upload, download, rename and delete.
// The place you're in lives in the address (#root=…&path=…), so Back works and a folder can be bookmarked.
// Needs rhodes-common.js loaded first.
'use strict';

const rootTabsElement = document.getElementById('rootTabs');
const breadcrumbElement = document.getElementById('breadcrumb');
const folderNoteElement = document.getElementById('folderNote');
const fileListElement = document.getElementById('fileList');
const browserMessageElement = document.getElementById('browserMessage');
const browserPanel = document.getElementById('browserPanel');
const previewPanel = document.getElementById('previewPanel');
const previewBodyElement = document.getElementById('previewBody');
const previewNoteElement = document.getElementById('previewNote');
const previewEarlierButton = document.getElementById('previewEarlierButton');
const nameFilterInput = document.getElementById('nameFilter');
const lineFilterInput = document.getElementById('lineFilter');
const uploadInput = document.getElementById('uploadInput');

let fileRoots = [];
let currentRootName = '';
let currentFolderPath = '';
let currentFolderReadOnly = false;
let folderEntries = [];
let previewState = null; // { path, text, startByte, totalBytes, kind }

// ---------- helpers ----------

function joinPath(folderPath, entryName) {
    return folderPath ? folderPath + '/' + entryName : entryName;
}

function parentOf(entryPath) {
    const slashIndex = entryPath.lastIndexOf('/');
    return slashIndex < 0 ? '' : entryPath.slice(0, slashIndex);
}

function formatSize(byteCount) {
    if (byteCount === null || byteCount === undefined) return '';
    if (byteCount < 1024) return byteCount + ' B';
    if (byteCount < 1024 ** 2) return (byteCount / 1024).toFixed(1) + ' KB';
    if (byteCount < 1024 ** 3) return (byteCount / 1024 ** 2).toFixed(1) + ' MB';
    return (byteCount / 1024 ** 3).toFixed(2) + ' GB';
}

function fileQuery(entryPath) {
    return 'root=' + encodeURIComponent(currentRootName) + '&path=' + encodeURIComponent(entryPath);
}

function showBrowserMessage(messageText, isError) {
    browserMessageElement.hidden = !messageText;
    browserMessageElement.textContent = messageText || '';
    browserMessageElement.style.color = isError ? 'var(--danger)' : '';
}

async function postJson(url, body) {
    const response = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    if (!response.ok) throw new Error(await readErrorText(response));
    return response;
}

// ---------- navigation ----------

function readLocation() {
    const hashParameters = new URLSearchParams(location.hash.slice(1));
    return { rootName: hashParameters.get('root') || '', folderPath: hashParameters.get('path') || '' };
}

function goTo(rootName, folderPath) {
    const newHash = '#root=' + encodeURIComponent(rootName) + '&path=' + encodeURIComponent(folderPath);
    if (location.hash === newHash) loadFolder();
    else location.hash = newHash;
}

function renderRootTabs() {
    rootTabsElement.replaceChildren();
    for (const fileRoot of fileRoots) {
        const rootTab = addElement(rootTabsElement, 'button', 'type-tab', fileRoot.name.toUpperCase() + (fileRoot.readOnly ? ' · READ-ONLY' : ''));
        rootTab.type = 'button';
        rootTab.setAttribute('role', 'tab');
        rootTab.setAttribute('aria-selected', String(fileRoot.name === currentRootName));
        rootTab.disabled = !fileRoot.exists;
        rootTab.title = fileRoot.exists ? '' : "this folder doesn't exist";
        rootTab.addEventListener('click', () => goTo(fileRoot.name, ''));
    }
}

function renderBreadcrumb() {
    breadcrumbElement.replaceChildren();
    const pathSegments = currentFolderPath ? currentFolderPath.split('/') : [];
    const rootButton = addElement(breadcrumbElement, 'button', null, currentRootName);
    rootButton.type = 'button';
    rootButton.addEventListener('click', () => goTo(currentRootName, ''));
    pathSegments.forEach((pathSegment, segmentIndex) => {
        addElement(breadcrumbElement, 'span', null, '/');
        const segmentButton = addElement(breadcrumbElement, 'button', null, pathSegment);
        segmentButton.type = 'button';
        segmentButton.addEventListener('click', () => goTo(currentRootName, pathSegments.slice(0, segmentIndex + 1).join('/')));
    });
}

function renderFileList() {
    fileListElement.replaceChildren();
    const filterText = nameFilterInput.value.trim().toLowerCase();
    const shownEntries = folderEntries.filter(folderEntry => !filterText || folderEntry.name.toLowerCase().includes(filterText));
    if (shownEntries.length === 0) {
        addElement(fileListElement, 'span', 'readout-empty preview-empty', folderEntries.length === 0 ? 'empty folder' : 'nothing matches');
        return;
    }

    for (const folderEntry of shownEntries) {
        const entryPath = joinPath(currentFolderPath, folderEntry.name);
        const entryRow = addElement(fileListElement, 'div', 'file-row' + (folderEntry.isFolder ? ' folder' : '') + (folderEntry.leadsOutside ? ' blocked' : '') + (previewState && previewState.path === entryPath ? ' selected' : ''));
        entryRow.setAttribute('role', 'listitem');
        entryRow.title = folderEntry.leadsOutside ? 'a link that leads outside this root' : folderEntry.isLink ? 'link' : '';
        addElement(entryRow, 'span', 'file-icon', folderEntry.isFolder ? '▸' : folderEntry.isLink ? '↪' : '·');
        addElement(entryRow, 'span', 'file-name', folderEntry.name);
        addElement(entryRow, 'span', 'file-size', formatSize(folderEntry.size));
        addElement(entryRow, 'span', 'file-modified', folderEntry.modifiedAt ? formatWhen(folderEntry.modifiedAt) : '');
        const actionsElement = addElement(entryRow, 'span', 'file-actions');

        if (folderEntry.leadsOutside) continue;
        entryRow.addEventListener('click', () => folderEntry.isFolder ? goTo(currentRootName, entryPath) : openPreview(entryPath));
        addRowAction(actionsElement, folderEntry.isFolder ? 'ZIP' : 'GET', () => downloadEntry(entryPath, folderEntry.isFolder));
        if (!currentFolderReadOnly) {
            addRowAction(actionsElement, 'RENAME', () => renameEntry(entryPath, folderEntry.name));
            addRowAction(actionsElement, 'DELETE', () => deleteEntry(entryPath, folderEntry.name, folderEntry.isFolder));
        }
    }
}

function addRowAction(actionsElement, labelText, onClick) {
    const actionButton = addElement(actionsElement, 'button', 'turn-action', labelText);
    actionButton.type = 'button';
    actionButton.addEventListener('click', clickEvent => {
        clickEvent.stopPropagation();
        onClick();
    });
}

async function loadFolder() {
    const requestedLocation = readLocation();
    const knownRoot = fileRoots.find(fileRoot => fileRoot.name === requestedLocation.rootName && fileRoot.exists) || fileRoots.find(fileRoot => fileRoot.exists);
    if (!knownRoot) {
        fileListElement.replaceChildren();
        addElement(fileListElement, 'span', 'readout-empty preview-empty', 'none of the folder roots exist on this computer');
        return;
    }

    currentRootName = knownRoot.name;
    currentFolderPath = knownRoot.name === requestedLocation.rootName ? requestedLocation.folderPath : '';
    renderRootTabs();
    renderBreadcrumb();
    showBrowserMessage('');
    try {
        const response = await fetch('/files/list?' + fileQuery(currentFolderPath), { cache: 'no-store' });
        if (!response.ok) throw new Error(await readErrorText(response));
        const folderListing = await response.json();
        folderEntries = folderListing.entries;
        currentFolderReadOnly = folderListing.readOnly;
        folderNoteElement.textContent = folderEntries.length + ' items' + (currentFolderReadOnly ? ' · read-only' : '');
    } catch (error) {
        folderEntries = [];
        showBrowserMessage(error.message, true);
    }

    for (const changeButton of [document.getElementById('newFolderButton'), document.getElementById('uploadButton')]) {
        changeButton.disabled = currentFolderReadOnly;
    }

    document.getElementById('upButton').disabled = currentFolderPath === '';
    renderFileList();
}

// ---------- preview ----------

function closePreview() {
    previewState = null;
    previewPanel.hidden = true;
    document.querySelector('.files-grid').classList.remove('previewing');
    renderFileList();
}

async function openPreview(entryPath) {
    previewState = { path: entryPath, text: '', startByte: 0, totalBytes: 0, kind: 'loading' };
    previewPanel.hidden = false;
    document.querySelector('.files-grid').classList.add('previewing');
    document.getElementById('previewTitle').textContent = entryPath.split('/').pop().toUpperCase();
    previewNoteElement.textContent = 'loading…';
    previewBodyElement.replaceChildren();
    lineFilterInput.value = '';
    renderFileList();
    await loadPreviewChunk(null);
}

/**
 * Loads the chunk that ends at endByte (the end of the file when null) and puts it in front of what's shown.
 */
async function loadPreviewChunk(endByte) {
    const shownPath = previewState.path;
    const endParameter = endByte === null ? '' : '&end=' + endByte;
    try {
        const response = await fetch('/files/preview?' + fileQuery(shownPath) + endParameter, { cache: 'no-store' });
        if (!response.ok) throw new Error(await readErrorText(response));
        const previewChunk = await response.json();
        if (!previewState || previewState.path !== shownPath) return;
        previewState.kind = previewChunk.kind;
        previewState.totalBytes = previewChunk.totalBytes;
        if (previewChunk.kind === 'text') {
            previewState.text = previewChunk.text + (endByte === null ? '' : previewState.text);
            previewState.startByte = previewChunk.startByte;
        }

        renderPreview();
    } catch (error) {
        previewNoteElement.textContent = '';
        previewBodyElement.replaceChildren();
        addElement(previewBodyElement, 'p', 'readout-empty preview-empty', error.message);
    }
}

function renderPreview() {
    previewBodyElement.replaceChildren();
    previewEarlierButton.hidden = !(previewState.kind === 'text' && previewState.startByte > 0);
    lineFilterInput.hidden = previewState.kind !== 'text';

    if (previewState.kind === 'image') {
        previewNoteElement.textContent = formatSize(previewState.totalBytes);
        const previewImage = addElement(previewBodyElement, 'img');
        previewImage.alt = previewState.path;
        previewImage.src = '/files/raw?' + fileQuery(previewState.path);
        return;
    }

    if (previewState.kind === 'binary') {
        previewNoteElement.textContent = formatSize(previewState.totalBytes);
        addElement(previewBodyElement, 'p', 'readout-empty preview-empty', "binary file · no preview, but it can be downloaded");
        return;
    }

    const shownBytes = previewState.totalBytes - previewState.startByte;
    previewNoteElement.textContent = previewState.startByte > 0 ? 'last ' + formatSize(shownBytes) + ' of ' + formatSize(previewState.totalBytes) : formatSize(previewState.totalBytes);

    const filterText = lineFilterInput.value.trim().toLowerCase();
    const previewText = addElement(previewBodyElement, 'pre');
    const allLines = previewState.text.split('\n');
    const shownLines = filterText ? allLines.filter(lineText => lineText.toLowerCase().includes(filterText)) : allLines;
    // Log lines with errors and warnings get colored, so problems stand out while scrolling.
    for (const lineText of shownLines) {
        const lineElement = addElement(previewText, 'span', 'preview-line', lineText + '\n');
        if (/\b(error|exception|fatal|fail(ed|ure)?)\b/i.test(lineText)) lineElement.classList.add('error-line');
        else if (/\bwarn(ing)?\b/i.test(lineText)) lineElement.classList.add('warning-line');
    }

    if (filterText) previewNoteElement.textContent += ' · ' + shownLines.length + ' matching lines';
    // Logs are read from the end, so a fresh preview starts scrolled to the bottom.
    if (!filterText) previewBodyElement.scrollTop = previewBodyElement.scrollHeight;
}

// ---------- changes ----------

function downloadEntry(entryPath, isFolder) {
    const downloadLink = addElement(document.body, 'a');
    downloadLink.href = isFolder ? '/files/zip?' + fileQuery(entryPath) : '/files/raw?' + fileQuery(entryPath) + '&download=true';
    downloadLink.download = '';
    downloadLink.click();
    downloadLink.remove();
}

async function askForName(title, currentName) {
    // showDialog has no text box, so the browser's own prompt it is.
    const enteredName = window.prompt(title, currentName || '');
    return enteredName === null ? null : enteredName.trim();
}

async function createFolder() {
    const folderName = await askForName('New folder name', '');
    if (!folderName) return;
    try {
        await postJson('/files/folder', { root: currentRootName, path: currentFolderPath, name: folderName });
        await loadFolder();
    } catch (error) {
        showBrowserMessage(error.message, true);
    }
}

async function renameEntry(entryPath, currentName) {
    const newName = await askForName('Rename "' + currentName + '" to', currentName);
    if (!newName || newName === currentName) return;
    try {
        await postJson('/files/rename', { root: currentRootName, path: entryPath, name: newName });
        if (previewState && previewState.path === entryPath) closePreview();
        await loadFolder();
    } catch (error) {
        showBrowserMessage(error.message, true);
    }
}

async function deleteEntry(entryPath, entryName, isFolder) {
    const confirmed = await showDialog({
        title: isFolder ? 'DELETE FOLDER?' : 'DELETE FILE?',
        message: '"' + entryName + '" moves to .rhodes-trash in ' + currentRootName + '. Empty that folder in Dolphin to free the space.',
        confirmText: 'DELETE',
        cancelText: 'CANCEL',
        danger: true,
    });
    if (!confirmed) return;
    try {
        await postJson('/files/delete', { root: currentRootName, path: entryPath });
        if (previewState && previewState.path === entryPath) closePreview();
        await loadFolder();
    } catch (error) {
        showBrowserMessage(error.message, true);
    }
}

async function uploadFiles(fileList) {
    if (currentFolderReadOnly || fileList.length === 0) return;
    const uploadForm = new FormData();
    uploadForm.append('root', currentRootName);
    uploadForm.append('path', currentFolderPath);
    for (const chosenFile of fileList) uploadForm.append('files', chosenFile, chosenFile.name);
    showBrowserMessage('uploading ' + fileList.length + (fileList.length === 1 ? ' file…' : ' files…'), false);
    try {
        const response = await fetch('/files/upload', { method: 'POST', body: uploadForm });
        if (!response.ok) throw new Error(await readErrorText(response));
        const savedNames = await response.json();
        await loadFolder();
        showBrowserMessage('uploaded ' + savedNames.join(', '), false);
    } catch (error) {
        showBrowserMessage(error.message, true);
    }
}

// ---------- wiring ----------

document.getElementById('upButton').addEventListener('click', () => goTo(currentRootName, parentOf(currentFolderPath)));
document.getElementById('refreshButton').addEventListener('click', loadFolder);
document.getElementById('newFolderButton').addEventListener('click', createFolder);
document.getElementById('uploadButton').addEventListener('click', () => uploadInput.click());
document.getElementById('zipButton').addEventListener('click', () => downloadEntry(currentFolderPath, true));
uploadInput.addEventListener('change', async () => {
    await uploadFiles(uploadInput.files);
    uploadInput.value = '';
});
nameFilterInput.addEventListener('input', renderFileList);
lineFilterInput.addEventListener('input', () => { if (previewState) renderPreview(); });
document.getElementById('previewCloseButton').addEventListener('click', closePreview);
document.getElementById('previewReloadButton').addEventListener('click', () => { if (previewState) openPreview(previewState.path); });
document.getElementById('previewDownloadButton').addEventListener('click', () => { if (previewState) downloadEntry(previewState.path, false); });
previewEarlierButton.addEventListener('click', () => { if (previewState) loadPreviewChunk(previewState.startByte); });

browserPanel.addEventListener('dragover', dragEvent => {
    if (currentFolderReadOnly) return;
    dragEvent.preventDefault();
    browserPanel.classList.add('dropping');
});
browserPanel.addEventListener('dragleave', () => browserPanel.classList.remove('dropping'));
browserPanel.addEventListener('drop', dragEvent => {
    dragEvent.preventDefault();
    browserPanel.classList.remove('dropping');
    uploadFiles(dragEvent.dataTransfer.files);
});

window.addEventListener('hashchange', () => {
    closePreview();
    nameFilterInput.value = '';
    loadFolder();
});
document.addEventListener('keydown', keyEvent => {
    if (keyEvent.key === 'Escape' && previewState && !isDialogOpen()) closePreview();
});

(async () => {
    try {
        const response = await fetch('/files/roots', { cache: 'no-store' });
        if (!response.ok) throw new Error(await readErrorText(response));
        fileRoots = await response.json();
    } catch (error) {
        showBrowserMessage("couldn't load the folder roots: " + error.message, true);
        return;
    }

    await loadFolder();
})();

startModelStatusPolling(modelStatus => {
    const modelChip = document.getElementById('modelChip');
    modelChip.dataset.state = modelStatus.state;
    modelChip.textContent = describeModelChip(modelStatus.state, modelStatus.tokensPerSecond);
    modelChip.title = modelStatus.detail || '';
});
