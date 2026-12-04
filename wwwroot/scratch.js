// Rhodes scratch chat: a throwaway chat with any persona on whichever engine is running.
// The history lives in this tab only (sessionStorage, so a reload keeps it); the core saves nothing.
// Needs rhodes-common.js, marked and DOMPurify loaded first.
'use strict';

const scratchStorageKey = 'rhodesScratchState';
const markdownReady = typeof window.marked !== 'undefined' && typeof window.DOMPurify !== 'undefined';

const personaSelect = document.getElementById('personaSelect');
const personaNameInput = document.getElementById('personaName');
const systemPromptInput = document.getElementById('systemPrompt');
const temperatureSlider = document.getElementById('temperatureSlider');
const temperatureValueElement = document.getElementById('temperatureValue');
const thinkingTabs = document.querySelectorAll('#thinkingTabs [data-thinking]');
const personaMessageElement = document.getElementById('personaMessage');
const messagesElement = document.getElementById('messages');
const emptyNoteElement = document.getElementById('emptyNote');
const messageForm = document.getElementById('messageForm');
const messageInput = document.getElementById('messageInput');
const sendButton = document.getElementById('sendButton');
const stopButton = document.getElementById('stopButton');
const statusLineElement = document.getElementById('statusLine');

let savedPersonas = [];
let conversationMessages = []; // { role: 'user' | 'assistant', content, reasoning }
let thinkingChoice = 'off';
let runningController = null;

// ---------- state in this tab ----------

function saveTabState() {
    const tabState = {
        name: personaNameInput.value,
        systemPrompt: systemPromptInput.value,
        temperature: Number(temperatureSlider.value),
        thinking: thinkingChoice,
        messages: conversationMessages,
    };
    try { sessionStorage.setItem(scratchStorageKey, JSON.stringify(tabState)); } catch { }
}

function loadTabState() {
    try {
        const savedText = sessionStorage.getItem(scratchStorageKey);
        return savedText ? JSON.parse(savedText) : null;
    } catch {
        return null;
    }
}

// ---------- persona settings ----------

function setThinking(newThinking) {
    thinkingChoice = newThinking;
    for (const thinkingTab of thinkingTabs) {
        thinkingTab.setAttribute('aria-selected', String(thinkingTab.dataset.thinking === newThinking));
    }
}

function showTemperature() {
    temperatureValueElement.textContent = Number(temperatureSlider.value).toFixed(2);
}

function showPersonaName() {
    const personaName = personaNameInput.value.trim() || 'SCRATCH';
    document.getElementById('scratchTitle').textContent = personaName.toUpperCase();
    document.getElementById('scratchPortrait').textContent = personaName[0].toUpperCase();
    document.title = personaName + ' · Rhodes';
}

function applyPersona(persona) {
    personaNameInput.value = persona.name;
    systemPromptInput.value = persona.systemPrompt;
    temperatureSlider.value = persona.temperature;
    setThinking(persona.thinking || 'off');
    showTemperature();
    showPersonaName();
    renderMessages();
    saveTabState();
}

function showPersonaMessage(messageText, isError) {
    personaMessageElement.hidden = !messageText;
    personaMessageElement.textContent = messageText || '';
    personaMessageElement.style.color = isError ? 'var(--danger)' : '';
}

function fillPersonaSelect(selectedName) {
    personaSelect.replaceChildren();
    const placeholderOption = addElement(personaSelect, 'option', null, '— saved personas —');
    placeholderOption.value = '';
    for (const persona of savedPersonas) {
        const personaOption = addElement(personaSelect, 'option', null, persona.name);
        personaOption.value = persona.name;
    }

    personaSelect.value = savedPersonas.some(persona => persona.name === selectedName) ? selectedName : '';
}

async function loadPersonas(selectedName) {
    try {
        const response = await fetch('/scratch/personas', { cache: 'no-store' });
        if (!response.ok) throw new Error(await readErrorText(response));
        savedPersonas = await response.json();
        fillPersonaSelect(selectedName);
    } catch (error) {
        showPersonaMessage("couldn't load personas: " + error.message, true);
    }
}

async function savePersona() {
    const persona = {
        name: personaNameInput.value.trim(),
        systemPrompt: systemPromptInput.value,
        temperature: Number(temperatureSlider.value),
        thinking: thinkingChoice,
    };
    try {
        const response = await fetch('/scratch/personas', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(persona) });
        if (!response.ok) throw new Error(await readErrorText(response));
        savedPersonas = await response.json();
        fillPersonaSelect(persona.name);
        showPersonaMessage('saved ' + persona.name, false);
    } catch (error) {
        showPersonaMessage(error.message, true);
    }
}

async function deletePersona() {
    const personaName = personaSelect.value;
    if (!personaName) {
        showPersonaMessage('pick a saved persona first', true);
        return;
    }

    const confirmed = await showDialog({ title: 'DELETE PERSONA?', message: 'Removes "' + personaName + '" from the saved list. This chat keeps going.', confirmText: 'DELETE', cancelText: 'CANCEL', danger: true });
    if (!confirmed) return;
    const response = await fetch('/scratch/personas/' + encodeURIComponent(personaName), { method: 'DELETE' });
    if (response.ok) {
        savedPersonas = await response.json();
        fillPersonaSelect('');
        showPersonaMessage('deleted ' + personaName, false);
    } else {
        showPersonaMessage(await readErrorText(response), true);
    }
}

// ---------- rendering ----------

function renderMarkdownInto(targetElement, markdownText) {
    if (markdownReady) {
        targetElement.innerHTML = DOMPurify.sanitize(marked.parse(markdownText, { gfm: true, breaks: true }));
    } else {
        targetElement.textContent = markdownText;
    }
}

function addTurnAction(actionsElement, labelText, onClick) {
    const actionButton = addElement(actionsElement, 'button', 'turn-action', labelText);
    actionButton.type = 'button';
    actionButton.addEventListener('click', onClick);
    return actionButton;
}

/**
 * Builds one message. Returns the parts streaming needs to fill in: the answer text and the thinking text.
 */
function buildMessageElement(scratchMessage, messageIndex) {
    const isUser = scratchMessage.role === 'user';
    const roleClass = isUser ? 'user' : 'persona';
    const speakerName = isUser ? 'YOU' : (personaNameInput.value.trim() || 'SCRATCH').toUpperCase();
    const messageElement = addElement(messagesElement, 'div', 'message');
    addElement(messageElement, 'div', 'avatar cut-small label ' + roleClass, speakerName[0]);
    const bodyElement = addElement(messageElement, 'div', 'message-body');
    addElement(bodyElement, 'span', 'name label ' + roleClass, speakerName);

    const thinkingDetails = addElement(bodyElement, 'details', 'worked');
    addElement(thinkingDetails, 'summary', null, 'thinking');
    const thinkingElement = addElement(thinkingDetails, 'div', 'thinking-text', scratchMessage.reasoning || '');
    thinkingDetails.hidden = !scratchMessage.reasoning;

    const textElement = addElement(bodyElement, 'div', 'text ' + roleClass + (isUser ? '' : ' markdown'));
    if (isUser) textElement.textContent = scratchMessage.content;
    else renderMarkdownInto(textElement, scratchMessage.content);

    if (messageIndex !== null) {
        const actionsElement = addElement(bodyElement, 'div', 'turn-actions');
        addTurnAction(actionsElement, 'COPY', () => copyText(scratchMessage.content));
        addTurnAction(actionsElement, 'EDIT', () => startEditing(messageIndex, textElement, actionsElement));
        addTurnAction(actionsElement, 'DELETE', () => deleteMessage(messageIndex));
        const isLastReply = !isUser && messageIndex === conversationMessages.length - 1;
        if (isLastReply) addTurnAction(actionsElement, 'REGENERATE', regenerateReply);
    }

    return { messageElement, textElement, thinkingDetails, thinkingElement };
}

function renderMessages() {
    messagesElement.replaceChildren();
    conversationMessages.forEach((scratchMessage, messageIndex) => buildMessageElement(scratchMessage, messageIndex));
    emptyNoteElement.hidden = conversationMessages.length > 0;
}

function startEditing(messageIndex, textElement, actionsElement) {
    if (runningController) return;
    const editBox = document.createElement('textarea');
    editBox.className = 'scratch-input message-edit';
    editBox.value = conversationMessages[messageIndex].content;
    textElement.replaceWith(editBox);
    actionsElement.replaceChildren();
    addTurnAction(actionsElement, 'SAVE', () => {
        conversationMessages[messageIndex].content = editBox.value;
        saveTabState();
        renderMessages();
    });
    addTurnAction(actionsElement, 'CANCEL', renderMessages);
    editBox.focus();
}

function deleteMessage(messageIndex) {
    if (runningController) return;
    conversationMessages.splice(messageIndex, 1);
    saveTabState();
    renderMessages();
}

// ---------- talking to the core ----------

function setRunning(isRunning) {
    sendButton.hidden = isRunning;
    stopButton.hidden = !isRunning;
    messageInput.disabled = isRunning;
}

/**
 * Reads the core's event stream: one "data: {json}" block per event.
 */
async function readEventStream(response, onEvent) {
    const streamReader = response.body.getReader();
    const textDecoder = new TextDecoder();
    let pendingText = '';
    while (true) {
        const { value, done } = await streamReader.read();
        if (done) break;
        pendingText += textDecoder.decode(value, { stream: true });
        let blockEnd = pendingText.indexOf('\n\n');
        while (blockEnd >= 0) {
            const eventBlock = pendingText.slice(0, blockEnd);
            pendingText = pendingText.slice(blockEnd + 2);
            if (eventBlock.startsWith('data: ')) onEvent(JSON.parse(eventBlock.slice(6)));
            blockEnd = pendingText.indexOf('\n\n');
        }
    }
}

async function streamReply() {
    const historyToSend = conversationMessages.map(scratchMessage => ({ role: scratchMessage.role, content: scratchMessage.content }));
    const replyMessage = { role: 'assistant', content: '', reasoning: '' };
    const replyParts = buildMessageElement(replyMessage, null);
    emptyNoteElement.hidden = true;
    replyParts.messageElement.scrollIntoView({ block: 'end' });

    runningController = new AbortController();
    setRunning(true);
    statusLineElement.textContent = 'waiting for the model…';
    let renderPending = false;
    let failureText = null;

    function scheduleRender() {
        if (renderPending) return;
        renderPending = true;
        requestAnimationFrame(() => {
            renderPending = false;
            renderMarkdownInto(replyParts.textElement, replyMessage.content);
            replyParts.thinkingElement.textContent = replyMessage.reasoning;
            replyParts.thinkingDetails.hidden = !replyMessage.reasoning;
        });
    }

    try {
        const response = await fetch('/scratch/stream', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ messages: historyToSend, systemPrompt: systemPromptInput.value, temperature: Number(temperatureSlider.value), thinking: thinkingChoice }),
            signal: runningController.signal,
        });
        if (!response.ok) throw new Error(await readErrorText(response));
        await readEventStream(response, streamEvent => {
            if (streamEvent.type === 'reasoning') {
                replyMessage.reasoning += streamEvent.text;
                statusLineElement.textContent = 'thinking…';
                scheduleRender();
            } else if (streamEvent.type === 'content') {
                replyMessage.content += streamEvent.text;
                statusLineElement.textContent = 'writing…';
                scheduleRender();
            } else if (streamEvent.type === 'done') {
                replyMessage.content = streamEvent.answer;
                replyMessage.reasoning = streamEvent.reasoning || replyMessage.reasoning;
                const speedText = streamEvent.tokensPerSecond ? streamEvent.tokensPerSecond.toFixed(1) + ' tok/s' : '';
                const sizeText = streamEvent.promptTokens ? formatTokens(streamEvent.promptTokens) + ' in · ' + formatTokens(streamEvent.completionTokens) + ' out' : '';
                document.getElementById('lastReplyStatistics').textContent = [speedText, sizeText].filter(Boolean).join(' · ') || '—';
            } else if (streamEvent.type === 'error') {
                failureText = streamEvent.text;
            }
        });
    } catch (error) {
        if (error.name !== 'AbortError') failureText = error.message;
    } finally {
        runningController = null;
        setRunning(false);
    }

    // A stopped reply keeps what it had written so far; an empty or failed one is dropped.
    if (replyMessage.content.trim()) conversationMessages.push(replyMessage);
    statusLineElement.textContent = failureText ? '⚠ ' + failureText : '';
    saveTabState();
    renderMessages();
    messageInput.focus();
}

async function sendMessage() {
    const messageText = messageInput.value.trim();
    if (!messageText || runningController) return;
    conversationMessages.push({ role: 'user', content: messageText });
    messageInput.value = '';
    resizeMessageInput();
    saveTabState();
    renderMessages();
    await streamReply();
}

async function regenerateReply() {
    if (runningController || conversationMessages.length === 0) return;
    if (conversationMessages[conversationMessages.length - 1].role === 'assistant') conversationMessages.pop();
    renderMessages();
    await streamReply();
}

async function clearChat() {
    if (conversationMessages.length === 0) return;
    const confirmed = await showDialog({ title: 'CLEAR THIS CHAT?', message: "It isn't saved anywhere, so it's gone for good. The persona stays.", confirmText: 'CLEAR', cancelText: 'CANCEL', danger: true });
    if (!confirmed) return;
    if (runningController) runningController.abort();
    conversationMessages = [];
    saveTabState();
    renderMessages();
}

function resizeMessageInput() {
    messageInput.style.height = 'auto';
    messageInput.style.height = messageInput.scrollHeight + 'px';
}

async function loadEngineReadout() {
    try {
        const response = await fetch('/scratch/engine', { cache: 'no-store' });
        const engineInfo = await response.json();
        document.getElementById('engineName').textContent = engineInfo.engineName || '—';
        document.getElementById('engineModel').textContent = engineInfo.model || '—';
        document.getElementById('engineContext').textContent = engineInfo.contextTokens ? formatTokens(engineInfo.contextTokens) + ' tok' : '—';
    } catch { }
}

// ---------- wiring ----------

personaSelect.addEventListener('change', () => {
    const chosenPersona = savedPersonas.find(persona => persona.name === personaSelect.value);
    if (chosenPersona) applyPersona(chosenPersona);
});
personaNameInput.addEventListener('input', () => { showPersonaName(); saveTabState(); });
systemPromptInput.addEventListener('input', saveTabState);
temperatureSlider.addEventListener('input', () => { showTemperature(); saveTabState(); });
for (const thinkingTab of thinkingTabs) {
    thinkingTab.addEventListener('click', () => { setThinking(thinkingTab.dataset.thinking); saveTabState(); });
}

document.getElementById('savePersonaButton').addEventListener('click', savePersona);
document.getElementById('deletePersonaButton').addEventListener('click', deletePersona);
document.getElementById('clearButton').addEventListener('click', clearChat);
stopButton.addEventListener('click', () => { if (runningController) runningController.abort(); });
messageForm.addEventListener('submit', submitEvent => { submitEvent.preventDefault(); sendMessage(); });
messageInput.addEventListener('input', resizeMessageInput);
messageInput.addEventListener('keydown', keyEvent => {
    if (keyEvent.key === 'Enter' && !keyEvent.shiftKey && !keyEvent.isComposing) {
        keyEvent.preventDefault();
        sendMessage();
    }
});

const restoredState = loadTabState();
if (restoredState) {
    personaNameInput.value = restoredState.name || '';
    systemPromptInput.value = restoredState.systemPrompt || '';
    temperatureSlider.value = restoredState.temperature ?? 1;
    setThinking(restoredState.thinking || 'off');
    conversationMessages = restoredState.messages || [];
}

showTemperature();
showPersonaName();
renderMessages();
loadPersonas(restoredState ? restoredState.name : '').then(() => {
    // A fresh tab starts on the first saved persona instead of an empty prompt.
    if (!restoredState && savedPersonas.length > 0) {
        personaSelect.value = savedPersonas[0].name;
        applyPersona(savedPersonas[0]);
    }
});
loadEngineReadout();
startModelStatusPolling(modelStatus => {
    const modelChip = document.getElementById('modelChip');
    modelChip.dataset.state = modelStatus.state;
    modelChip.textContent = describeModelChip(modelStatus.state, modelStatus.tokensPerSecond);
    modelChip.title = modelStatus.detail || '';
});
