// Rhodes chat page: talks to the core's /chat/stream, /chats, /uploads and /status endpoints.
// Needs rhodes-common.js loaded first (helpers, status polling, dialogs).
'use strict';

const page = document.getElementById('page');
const messagesElement = document.getElementById('messages');
const chatListElement = document.getElementById('chatList');
const chatSearchInput = document.getElementById('chatSearch');
const messageInput = document.getElementById('messageInput');
const messageForm = document.getElementById('messageForm');
const sendButton = document.getElementById('sendButton');
const stopButton = document.getElementById('stopButton');
const attachButton = document.getElementById('attachButton');
const fileInput = document.getElementById('fileInput');
const jumpButton = document.getElementById('jumpButton');
const conversationSection = document.getElementById('conversationSection');
const identityLine = document.getElementById('identityLine');
const modelChip = document.getElementById('modelChip');
const modelBanner = document.getElementById('modelBanner');
const editBanner = document.getElementById('editBanner');
const compactionBar = document.getElementById('compactionBar');
const compactionText = document.getElementById('compactionText');
const stopConfirmBanner = document.getElementById('stopConfirmBanner');
const stopConfirmButton = document.getElementById('stopConfirmButton');
const stopConfirmCancelButton = document.getElementById('stopConfirmCancel');
const pendingAttachmentsElement = document.getElementById('pendingAttachments');
const drawerBackdrop = document.getElementById('drawerBackdrop');

const compactionStartFraction = 0.7;
const pastedTextAttachmentCharacters = 6000;
const baseDocumentTitle = 'Closure · Rhodes';
const markdownAvailable = typeof window.marked !== 'undefined' && typeof window.DOMPurify !== 'undefined';
const highlightingAvailable = typeof window.hljs !== 'undefined';

let currentConversationId = readStoredConversationId();
let thinkingSetting = 'auto';
// The chat's review mode (off, auto, on). New chats start from the dashboard default; a chat that picked its own keeps it.
let reviewDefault = 'auto';
let reviewSetting = 'auto';
// True when the mode was picked by hand for a chat that doesn't exist yet: the first message saves it with the chat.
let reviewPickedForNewChat = false;
// The chat's AUTO-APPROVE toggle. New chats start with it off; picked before the chat exists, it's saved with the first message.
let autoApproveSetting = false;
let autoApprovePickedForNewChat = false;
let talkToSetting = 'a';
let talkToPickedForNewChat = false;
let activeTurnController = null;
// The chat the running turn belongs to (known once the core sends its id), and whether Stop was pressed before that.
let activeTurnConversationId = null;
// True while the active turn is one this page is only watching (started elsewhere or before a reload).
let activeTurnIsWatch = false;
let stopRequestedEarly = false;
// A chat whose turn is still running on the core after the page came back to it (e.g. from home mid-reply).
let waitingForTurnConversationId = null;
let compactionInProgress = false;
let rerenderAfterTurn = false;
let modelReady = false;
let editingLastMessage = false;
let renameInProgress = false;
let pendingAttachments = [];
let unreadReply = false;

if (markdownAvailable) {
    DOMPurify.addHook('afterSanitizeAttributes', node => {
        if (node.tagName === 'A') {
            node.setAttribute('target', '_blank');
            node.setAttribute('rel', 'noopener noreferrer');
        }
    });
}

if (highlightingAvailable) {
    hljs.configure({ ignoreUnescapedHTML: true });
}

// ---------- small helpers ----------

function readStoredConversationId() {
    return readStorage(conversationStorageKey);
}

// ---------- drafts and scroll positions, per chat ----------
// Unsent text in the box is kept per chat (and for a new chat), so switching chats or reloading doesn't lose it.
// Each chat also remembers where it was scrolled to. Both live in this browser's storage; the core never sees them.

const draftsStorageKey = 'rhodes.drafts';
const scrollStorageKey = 'rhodes.scrollPositions';
const maximumRememberedChats = 60;

function readStoredMap(storageKey) {
    try { return JSON.parse(readStorage(storageKey) || '{}') || {}; } catch { return {}; }
}

// Writes the map back, keeping only the most recently touched chats.
function writeStoredMap(storageKey, storedMap) {
    const entries = Object.entries(storedMap).sort((first, second) => (second[1].at || 0) - (first[1].at || 0)).slice(0, maximumRememberedChats);
    writeStorage(storageKey, entries.length > 0 ? JSON.stringify(Object.fromEntries(entries)) : null);
}

function draftKey() {
    return currentConversationId || 'new';
}

function saveDraft() {
    const drafts = readStoredMap(draftsStorageKey);
    if (messageInput.value.trim()) drafts[draftKey()] = { text: messageInput.value, at: Date.now() };
    else delete drafts[draftKey()];
    writeStoredMap(draftsStorageKey, drafts);
}

function clearDraft() {
    const drafts = readStoredMap(draftsStorageKey);
    delete drafts[draftKey()];
    writeStoredMap(draftsStorageKey, drafts);
}

function restoreDraft() {
    const draft = readStoredMap(draftsStorageKey)[draftKey()];
    messageInput.value = draft ? draft.text : '';
    resizeMessageInput();
}

let scrollSaveTimer = null;

function rememberScrollPosition() {
    if (!currentConversationId || scrollSaveTimer) return;
    scrollSaveTimer = setTimeout(() => {
        scrollSaveTimer = null;
        if (!currentConversationId) return;
        const positions = readStoredMap(scrollStorageKey);
        positions[currentConversationId] = { y: Math.round(window.scrollY), atEnd: isNearBottom(), at: Date.now() };
        writeStoredMap(scrollStorageKey, positions);
    }, 250);
}

function restoreScrollPosition(conversationId) {
    const position = readStoredMap(scrollStorageKey)[conversationId];
    if (position && !position.atEnd) {
        window.scrollTo(0, position.y);
        updateJumpButton();
    } else {
        scrollToBottom();
    }
}

function storeConversationId(conversationId) {
    currentConversationId = conversationId;
    writeStorage(conversationStorageKey, conversationId);
}

function isNearBottom() {
    return window.innerHeight + window.scrollY >= document.body.scrollHeight - 80;
}

function scrollToBottom() {
    window.scrollTo(0, document.body.scrollHeight);
    updateJumpButton();
}

function updateJumpButton() {
    jumpButton.hidden = isNearBottom() || messagesElement.childElementCount === 0;
}

// "14:02" today, "Fri 14:02" within a week, otherwise the date.
function formatSentTime(isoText) {
    if (!isoText) return '';
    const sentAt = new Date(isoText);
    const ageInDays = (Date.now() - sentAt.getTime()) / 86400000;
    const timeText = sentAt.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    if (sentAt.toDateString() === new Date().toDateString()) return timeText;
    return ageInDays < 7 ? sentAt.toLocaleDateString([], { weekday: 'short' }) + ' ' + timeText : sentAt.toLocaleDateString();
}

// The core sends injected memories as a JSON array, because one memory can span several lines.
function parseMemoryList(memoriesText) {
    try {
        const parsed = JSON.parse(memoriesText);
        if (Array.isArray(parsed)) return parsed;
    } catch { }
    return memoriesText.split('\n');
}

// ---------- file viewer ----------

const languageByExtension = {
    cs: 'csharp', xml: 'xml', xaml: 'xml', csproj: 'xml', html: 'xml', json: 'json', ps1: 'powershell',
    js: 'javascript', ts: 'typescript', py: 'python', cpp: 'cpp', h: 'cpp', c: 'c', yaml: 'yaml', yml: 'yaml',
    ini: 'ini', cfg: 'ini', toml: 'ini', md: 'markdown', sql: 'sql', sh: 'bash', css: 'css',
};
const maximumHighlightedCharacters = 200000;
let fileViewer = null;
let stopArmed = false;
let stopConfirmTimer = null;
let shortcutsOverlayBackdrop = null;
let shortcutsOverlayFocusBeforeOpen = null;

function closeFileViewer() {
    if (!fileViewer) return false;
    fileViewer.remove();
    fileViewer = null;
    return true;
}

async function openFileViewer(uploadId, fileName, estimatedTokens) {
    const viewerShell = openViewerShell(fileName, false);
    addElement(viewerShell.actionsElement, 'span', 'file-viewer-size mono', estimatedTokens ? formatTokens(estimatedTokens) + ' TOK' : '');
    const copyButton = addElement(viewerShell.actionsElement, 'button', 'turn-action', 'COPY');
    copyButton.type = 'button';
    const viewerBody = addElement(viewerShell.containerElement, 'pre', 'file-viewer-body');
    const viewerCode = addElement(viewerBody, 'code', null, 'loading…');

    let fileText = '';
    try {
        const response = await fetch('/uploads/' + encodeURIComponent(uploadId));
        fileText = response.ok ? await response.text() : '';
        if (!viewerShell.isCurrent()) return;
        if (!response.ok) {
            viewerCode.textContent = "This file isn't stored on the core anymore.";
            return;
        }
    } catch (fetchError) {
        if (viewerShell.isCurrent()) viewerCode.textContent = "Couldn't load the file: " + fetchError.message;
        return;
    }

    const extension = fileName.includes('.') ? fileName.split('.').pop().toLowerCase() : '';
    const language = languageByExtension[extension];
    if (highlightingAvailable && language && hljs.getLanguage(language) && fileText.length <= maximumHighlightedCharacters) {
        viewerCode.innerHTML = hljs.highlight(fileText, { language }).value;
    } else {
        viewerCode.textContent = fileText;
    }
    copyButton.addEventListener('click', async () => {
        await copyText(fileText);
        copyButton.textContent = 'COPIED';
        setTimeout(() => { copyButton.textContent = 'COPY'; }, 1200);
    });
}

// An image attachment: kind on a fresh upload, mode on a chip the core sent back.
function isImageAttachment(attachment) {
    return attachment.kind === 'image' || (attachment.mode || '').startsWith('image');
}

function isVideoAttachment(attachment) {
    return attachment.kind === 'video' || (attachment.mode || '').startsWith('video');
}

// A file of a type nothing here can read (a .webp the model can't load, a .dll): it's kept, but only the note of what it
// is goes to Closure, never its contents.
function isUnreadableAttachment(attachment) {
    return attachment.kind === 'unreadable' || attachment.mode === 'file-unreadable';
}

// The extension of a name in caps ("WEBP" from "photo.webp"), or '' when there's none.
function fileExtensionWord(fileName) {
    const extensionMatch = /\.[A-Za-z0-9]+$/.exec((fileName || '').trim());
    return extensionMatch ? extensionMatch[0].slice(1).toUpperCase() : '';
}

// The chip label for a file nothing here can read: its type when there's one, else just "UNREADABLE".
function unreadableLabel(attachment) {
    const extensionWord = fileExtensionWord(attachment.fileName);
    return (extensionWord ? extensionWord + ' · ' : '') + 'UNREADABLE';
}

// The file name in a chip opens the file, when the core has it stored (it has an id). Images open in a new tab.
function addFileName(chipElement, attachment) {
    if (!attachment.id || isUnreadableAttachment(attachment)) return addElement(chipElement, 'span', 'file-name', attachment.fileName);
    const fileButton = addElement(chipElement, 'button', 'file-name file-open', attachment.fileName);
    fileButton.type = 'button';
    fileButton.title = 'Open ' + attachment.fileName;
    fileButton.addEventListener('click', clickEvent => {
        clickEvent.stopPropagation();
        if (isImageAttachment(attachment) || isVideoAttachment(attachment)) openMediaViewer('/uploads/' + encodeURIComponent(attachment.id) + '/raw', attachment.fileName, isVideoAttachment(attachment));
        else openFileViewer(attachment.id, attachment.fileName, attachment.estimatedTokens);
    });
    return fileButton;
}

// ---------- markdown, code blocks, highlighting ----------

function decorateCodeBlock(preElement) {
    const codeElement = preElement.querySelector('code');
    if (codeElement && highlightingAvailable) hljs.highlightElement(codeElement);
    const copyButton = addElement(preElement, 'button', 'copy-button', 'COPY');
    copyButton.type = 'button';
    copyButton.addEventListener('click', async () => {
        await copyText((codeElement || preElement).innerText);
        copyButton.textContent = 'COPIED';
        setTimeout(() => { copyButton.textContent = 'COPY'; }, 1200);
    });
}

// ---------- maths (KaTeX) ----------
// $…$ and \(…\) inline, $$…$$ and \[…\] as a block. Code blocks and `code` are left alone. Maths is taken out before
// Markdown runs (so _ and * inside it aren't read as emphasis), and KaTeX's output goes back in after sanitizing.
// A lone $ is only maths when it hugs its content: "$5 and $10" stays text.

const mathAvailable = typeof window.katex !== 'undefined';
const codeSegmentPattern = /(```[\s\S]*?(?:```|$)|~~~[\s\S]*?(?:~~~|$)|`[^`\n]+`)/;
const mathPattern = /\$\$([\s\S]+?)\$\$|\\\[([\s\S]+?)\\\]|\\\(([\s\S]+?)\\\)|(?<![\\$\w])\$(?=[^\s$])((?:[^$\n\\]|\\.)+?)(?<=[^\s\\])\$(?![\w$])/g;

function extractMath(rawText) {
    const formulas = [];
    const pieces = rawText.split(codeSegmentPattern).map((piece, pieceIndex) => {
        if (pieceIndex % 2 === 1) return piece;
        return piece.replace(mathPattern, (match, blockDollars, blockBrackets, inlineParentheses, inlineDollars) => {
            const isBlock = blockDollars !== undefined || blockBrackets !== undefined;
            formulas.push({ source: (blockDollars ?? blockBrackets ?? inlineParentheses ?? inlineDollars).trim(), isBlock });
            const placeholder = 'RHODESMATH' + (formulas.length - 1) + 'END';
            return isBlock ? '\n\n' + placeholder + '\n\n' : placeholder;
        });
    });
    return { text: pieces.join(''), formulas };
}

function putMathBack(html, formulas) {
    return html.replace(/(<p>)?RHODESMATH(\d+)END(<\/p>)?/g, (match, openingTag, formulaIndex, closingTag) => {
        const formula = formulas[Number(formulaIndex)];
        if (!formula) return match;
        const rendered = katex.renderToString(formula.source, { displayMode: formula.isBlock, throwOnError: false, output: 'html', trust: false, strict: 'ignore' });
        // A block formula stood in its own paragraph; it replaces that paragraph.
        if (formula.isBlock && openingTag && closingTag) return rendered;
        return (openingTag || '') + rendered + (closingTag || '');
    });
}

// ---------- diagrams (Mermaid) ----------
// A ```mermaid block in a finished reply is drawn as a diagram, with SOURCE to see the code. Mermaid is big, so it's
// loaded the first time a diagram shows up. Labels are plain SVG text and the SVG is sanitized, so nothing in it runs.

let mermaidLoading = null;
let mermaidDiagramCount = 0;

function loadMermaid() {
    if (!mermaidLoading) {
        mermaidLoading = new Promise((resolve, reject) => {
            const scriptElement = document.createElement('script');
            scriptElement.src = 'lib/mermaid/mermaid.min.js';
            scriptElement.onload = () => {
                window.mermaid.initialize({
                    startOnLoad: false,
                    securityLevel: 'strict',
                    theme: 'dark',
                    htmlLabels: false,
                    flowchart: { htmlLabels: false },
                    themeVariables: { primaryColor: '#231d33', primaryBorderColor: '#b18cff', lineColor: '#9aa6ad', fontFamily: 'Barlow, sans-serif' },
                });
                resolve(window.mermaid);
            };
            scriptElement.onerror = () => reject(new Error("Couldn't load lib/mermaid/mermaid.min.js"));
            document.head.appendChild(scriptElement);
        });
    }
    return mermaidLoading;
}

async function drawMermaidBlocks(containerElement) {
    const mermaidBlocks = [...containerElement.querySelectorAll('pre > code.language-mermaid')];
    if (mermaidBlocks.length === 0) return;
    let mermaidLibrary;
    try {
        mermaidLibrary = await loadMermaid();
    } catch {
        return;
    }
    for (const codeElement of mermaidBlocks) {
        const preElement = codeElement.parentElement;
        if (!preElement.isConnected || preElement.dataset.diagram) continue;
        preElement.dataset.diagram = 'pending';
        const source = codeElement.textContent;
        try {
            const { svg } = await mermaidLibrary.render('mermaid-diagram-' + (++mermaidDiagramCount), source);
            if (!preElement.isConnected) continue;
            const diagramElement = document.createElement('div');
            diagramElement.className = 'mermaid-diagram';
            diagramElement.innerHTML = DOMPurify.sanitize(svg, { USE_PROFILES: { svg: true, svgFilters: true } });
            const sourceButton = addElement(diagramElement, 'button', 'copy-button', 'SOURCE');
            sourceButton.type = 'button';
            sourceButton.title = 'Show the Mermaid code';
            preElement.before(diagramElement);
            preElement.hidden = true;
            preElement.dataset.diagram = 'drawn';
            sourceButton.addEventListener('click', () => {
                preElement.hidden = !preElement.hidden;
                sourceButton.textContent = preElement.hidden ? 'SOURCE' : 'HIDE';
            });
        } catch (diagramError) {
            preElement.dataset.diagram = 'failed';
            preElement.title = "Mermaid couldn't draw this: " + (diagramError && diagramError.message ? diagramError.message : diagramError);
        }
    }
}

// streaming: true while tokens are still arriving. Diagrams are only drawn once the part is finished.
function renderAnswer(answer, streaming) {
    answer.renderScheduled = false;
    if (!markdownAvailable) {
        answer.element.rawMarkdown = answer.rawText;
        answer.element.textContent = answer.rawText;
        return;
    }
    answer.element.rawMarkdown = answer.rawText;
    const { text, formulas } = mathAvailable ? extractMath(answer.rawText) : { text: answer.rawText, formulas: [] };
    const safeHtml = DOMPurify.sanitize(marked.parse(text, { gfm: true, breaks: true }));
    answer.element.innerHTML = formulas.length > 0 ? putMathBack(safeHtml, formulas) : safeHtml;
    answer.element.querySelectorAll('pre').forEach(decorateCodeBlock);
    if (!streaming) drawMermaidBlocks(answer.element);
}

// While streaming, re-render at most once per frame instead of on every token.
function scheduleAnswerRender(answer) {
    if (answer.renderScheduled) return;
    answer.renderScheduled = true;
    requestAnimationFrame(() => {
        const wasNearBottom = isNearBottom();
        renderAnswer(answer, true);
        if (wasNearBottom) scrollToBottom();
        else updateJumpButton();
    });
}

function createAnswer(parentElement, beforeElement, rawText) {
    const className = 'text closure' + (markdownAvailable ? ' markdown' : '');
    const answerElement = beforeElement ? createElementBefore(beforeElement, 'div', className) : addElement(parentElement, 'div', className);
    const answer = { element: answerElement, rawText: rawText || '', renderScheduled: false };
    if (answer.rawText) renderAnswer(answer);
    return answer;
}

// ---------- message building ----------

function addAttachmentChips(parentElement, attachments) {
    const attachmentRow = addElement(parentElement, 'div', 'attachment-row');
    for (const attachment of attachments) {
        // "indexed" = too big to read whole, so she searches it; older messages from before documents only say inline: false.
        const indexed = attachment.mode === 'indexed';
        const tooBig = attachment.inline === false && !indexed;
        const unreadable = isUnreadableAttachment(attachment);
        const chipElement = addElement(attachmentRow, 'span', 'attachment-chip static' + (indexed ? ' indexed' : unreadable ? ' unreadable' : isVideoAttachment(attachment) ? ' video' : tooBig ? ' too-big' : ''));
        addFileName(chipElement, attachment);
        const sizeText = attachment.estimatedTokens !== undefined ? formatTokens(attachment.estimatedTokens) + ' TOK' : '';
        const imageText = attachment.mode === 'image-unseen' ? 'IMAGE · NOT SEEN (NO VISION)' : 'IMAGE';
        const stillCount = (attachment.frameIds || []).length;
        const videoText = attachment.mode === 'video-unseen' ? 'VIDEO · DETAILS ONLY (NO VISION)' : 'VIDEO · ' + stillCount + ' STILLS · ' + sizeText;
        const unreadableText = unreadableLabel(attachment);
        const sizeElement = addElement(chipElement, 'span', 'file-size', isVideoAttachment(attachment) ? videoText : isImageAttachment(attachment) ? imageText : unreadable ? unreadableText : indexed ? sizeText + ' · SEARCHABLE' : tooBig ? sizeText + ' · TOO BIG TO READ YET' : sizeText);
        if (indexed) sizeElement.title = 'Too big to read whole: she got its map and the parts matching your message, and can search the rest.';
        if (unreadable) sizeElement.title = 'A note of what this file is went to Closure in place of its contents — this type isn\'t readable here.';
    }
    return attachmentRow;
}

// The pictures he attached, shown in his message instead of only as chips. Click opens one whole in the viewer.
function addAttachmentPictures(parentElement, attachments) {
    const pictures = attachments.filter(attachment => attachment.id && isImageAttachment(attachment));
    if (pictures.length === 0) return;
    const pictureRow = addElement(parentElement, 'div', 'attachment-pictures');
    for (const attachment of pictures) {
        const pictureLink = addElement(pictureRow, 'a', 'sent-image');
        pictureLink.href = '/uploads/' + encodeURIComponent(attachment.id) + '/raw';
        pictureLink.target = '_blank';
        pictureLink.rel = 'noopener';
        const pictureImage = addElement(pictureLink, 'img', null);
        pictureImage.src = pictureLink.href;
        pictureImage.loading = 'lazy';
        pictureImage.alt = attachment.fileName;
        openLinkInViewer(pictureLink, attachment.fileName);
    }
}

function createUserMessage(parentElement, messageText, attachments, sentAt, isSummarized) {
    const messageElement = addElement(parentElement, 'div', 'message from-user' + (isSummarized ? ' summarized' : ''));
    messageElement.messageText = messageText;
    messageElement.attachments = attachments || [];
    addElement(messageElement, 'div', 'avatar user cut-small label', 'S');
    const bodyElement = addElement(messageElement, 'div', 'message-body');
    const nameLine = addElement(bodyElement, 'div');
    addElement(nameLine, 'span', 'name user label', 'SHAPTO');
    const sentTimeElement = addElement(nameLine, 'span', 'sent-time mono', formatSentTime(sentAt));
    if (sentAt) sentTimeElement.title = new Date(sentAt).toLocaleString();
    if (messageText) addElement(bodyElement, 'p', 'text user', messageText);
    addAttachmentPictures(bodyElement, messageElement.attachments);
    const attachmentRow = messageElement.attachments.length > 0 ? addAttachmentChips(bodyElement, messageElement.attachments) : null;
    return { messageElement, bodyElement, attachmentRow };
}

// Who wrote a reply: "b" is Closure B on haven, "a-haven" is Closure answering from haven while the laptop's engine is off.
function showSpeaker(closureMessage, answeredBy) {
    if (answeredBy === 'b') {
        closureMessage.nameElement.textContent = 'CLOSURE B';
        closureMessage.avatarElement.textContent = 'B';
    } else if (answeredBy === 'a-haven') {
        closureMessage.nameElement.textContent = 'CLOSURE · ON HAVEN';
    }
}

// COPY by her name: the whole reply as Markdown, every part of it (not the thinking or tool steps).
function addCopyReplyButton(nameLine, messageElement) {
    const copyButton = addElement(nameLine, 'button', 'pin-button copy-reply mono', 'COPY');
    copyButton.type = 'button';
    copyButton.title = 'Copy the whole reply as Markdown';
    copyButton.addEventListener('click', async () => {
        const replyText = [...messageElement.querySelectorAll('.text.closure')]
            .map(answerElement => (answerElement.rawMarkdown ?? answerElement.innerText).trim())
            .filter(Boolean)
            .join('\n\n');
        await copyText(replyText);
        copyButton.textContent = 'COPIED';
        setTimeout(() => { copyButton.textContent = 'COPY'; }, 1200);
    });
}

function createClosureMessage(parentElement, isSummarized) {
    const messageElement = addElement(parentElement, 'div', 'message from-closure' + (isSummarized ? ' summarized' : ''));
    const avatarElement = addElement(messageElement, 'div', 'avatar closure cut-small label', 'C');
    const bodyElement = addElement(messageElement, 'div', 'message-body');
    const nameLine = addElement(bodyElement, 'div');
    const nameElement = addElement(nameLine, 'span', 'name closure label', 'CLOSURE');
    const sentTimeElement = addElement(nameLine, 'span', 'sent-time mono');
    const metaLine = addElement(nameLine, 'span', 'meta-line mono');
    addCopyReplyButton(nameLine, messageElement);
    const workedDetails = addElement(bodyElement, 'details', 'worked');
    const workedSummary = addElement(workedDetails, 'summary', null, 'THINKING');
    const thinkingText = addElement(workedDetails, 'div', 'thinking-text');
    workedDetails.hidden = true;
    return { messageElement, bodyElement, sentTimeElement, metaLine, workedDetails, workedSummary, thinkingText, avatarElement, nameElement, toolCount: 0, thinkingLevelText: '' };
}

function showSentTime(sentTimeElement, sentAt) {
    sentTimeElement.textContent = formatSentTime(sentAt);
    if (sentAt) sentTimeElement.title = new Date(sentAt).toLocaleString();
}

// "thinking light · 2.1 s · 312 tok · 33.6 t/s" next to her name.
function describeStatistics(statistics, thinkingLevelText) {
    const parts = [];
    if (thinkingLevelText) parts.push('thinking ' + thinkingLevelText);
    if (statistics) {
        parts.push(statistics.seconds.toFixed(1) + ' s');
        parts.push(statistics.generatedTokens.toLocaleString() + ' tok');
        if (statistics.tokensPerSecond) parts.push(statistics.tokensPerSecond.toFixed(1) + ' t/s');
    }
    return parts.join(' · ');
}

function updateWorkedSummary(closureMessage) {
    const parts = [];
    if (closureMessage.thinkingText.textContent.length > 0) parts.push('THOUGHT · ' + closureMessage.thinkingText.textContent.length.toLocaleString() + ' CHARS');
    if (closureMessage.toolCount > 0) parts.push(closureMessage.toolCount + (closureMessage.toolCount === 1 ? ' TOOL' : ' TOOLS'));
    if (parts.length === 0 && closureMessage.noteCount > 0) parts.push('NOTES');
    closureMessage.workedSummary.textContent = parts.join(' · ') || 'THINKING';
    closureMessage.workedDetails.hidden = parts.length === 0;
}

// Tool results mark what isn't text: [[rhodes-images:id,id]] for stills she was shown (read_video),
// [[rhodes-file:id|name|bytes]] for a file she sent (send_files),
// [[rhodes-artifact:id|version|title]] for an artifact she made or changed (create_artifact, edit_artifact).
const toolImagesPattern = /\[\[rhodes-images:([a-f0-9,]+)\]\]/g;
const toolFilePattern = /\[\[rhodes-file:([a-f0-9]{12})\|([^|\]]+)\|(\d+)\]\]/g;
const toolArtifactPattern = /\[\[rhodes-artifact:([a-f0-9]{12})\|(\d+)\|([^|\]]+)\]\]/g;

function parseToolImages(resultText) {
    return [...String(resultText || '').matchAll(toolImagesPattern)].flatMap(match => match[1].split(',').filter(Boolean));
}

function parseSentFiles(resultText) {
    return [...String(resultText || '').matchAll(toolFilePattern)].map(match => ({ id: match[1], fileName: match[2], bytes: Number(match[3]) }));
}

function parseArtifacts(resultText) {
    return [...String(resultText || '').matchAll(toolArtifactPattern)].map(match => ({ id: match[1], version: Number(match[2]), title: match[3] }));
}

function stripToolMarkers(resultText) {
    return String(resultText || '').replace(toolImagesPattern, '').replace(toolFilePattern, '').replace(toolArtifactPattern, '').trim();
}

function formatBytes(bytes) {
    if (bytes < 1024) return bytes + ' B';
    if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KB';
    if (bytes < 1024 * 1024 * 1024) return (bytes / 1024 / 1024).toFixed(1) + ' MB';
    return (bytes / 1024 / 1024 / 1024).toFixed(2) + ' GB';
}

const previewableImagePattern = /\.(png|jpe?g|gif|webp|bmp)$/i;

// A file she sent: a download card in her reply. An image also shows as a picture above its card.
function addSentFileCard(closureMessage, sentFile, beforeElement) {
    if (previewableImagePattern.test(sentFile.fileName)) {
        const previewLink = beforeElement ? createElementBefore(beforeElement, 'a', 'sent-image') : addElement(closureMessage.bodyElement, 'a', 'sent-image');
        previewLink.href = '/outbox/' + encodeURIComponent(sentFile.id) + '?inline=true';
        previewLink.target = '_blank';
        previewLink.rel = 'noopener';
        const previewImage = addElement(previewLink, 'img', null);
        previewImage.src = previewLink.href;
        previewImage.loading = 'lazy';
        previewImage.alt = sentFile.fileName;
        openLinkInViewer(previewLink, sentFile.fileName);
    }
    const cardElement = beforeElement ? createElementBefore(beforeElement, 'a', 'sent-file') : addElement(closureMessage.bodyElement, 'a', 'sent-file');
    cardElement.href = '/outbox/' + encodeURIComponent(sentFile.id);
    cardElement.download = sentFile.fileName;
    addElement(cardElement, 'span', 'sent-file-icon label', sentFile.fileName.toLowerCase().endsWith('.zip') ? 'ZIP' : 'FILE');
    addElement(cardElement, 'span', 'sent-file-name', sentFile.fileName);
    addElement(cardElement, 'span', 'sent-file-size mono', formatBytes(sentFile.bytes) + ' · DOWNLOAD');
    return cardElement;
}

// An artifact she made or changed: a card in her reply that opens that version in the artifact viewer.
function addArtifactCard(closureMessage, artifact, beforeElement) {
    const cardElement = beforeElement ? createElementBefore(beforeElement, 'button', 'sent-file artifact-card') : addElement(closureMessage.bodyElement, 'button', 'sent-file artifact-card');
    cardElement.type = 'button';
    cardElement.title = 'Open ' + artifact.title;
    addElement(cardElement, 'span', 'sent-file-icon label', 'ARTIFACT');
    addElement(cardElement, 'span', 'sent-file-name', artifact.title);
    addElement(cardElement, 'span', 'sent-file-size mono', 'V' + artifact.version + ' · OPEN');
    cardElement.addEventListener('click', () => openArtifactViewer(artifact.id, artifact.version));
    return cardElement;
}

function artifactVersionUrl(artifactId, versionNumber, endpoint) {
    return '/artifacts/' + encodeURIComponent(artifactId) + '/v/' + versionNumber + '/' + endpoint;
}

// ---------- viewer: a panel docked beside the chat on wide screens, a pop-up on narrow ones ----------

const sidePanelElement = document.getElementById('sidePanel');
// Wide enough for the chat and a useful panel side by side; narrower windows get the pop-up instead.
const sidePanelQuery = window.matchMedia('(min-width: 1100px)');
let sidePanelToken = 0;

function closeSidePanel() {
    if (!page.classList.contains('side-open')) return false;
    page.classList.remove('side-open');
    sidePanelElement.replaceChildren();
    sidePanelToken++;
    return true;
}

sidePanelQuery.addEventListener('change', () => {
    if (!sidePanelQuery.matches) closeSidePanel();
});

// The frame every viewer is built in: a header (title, then whatever buttons the caller adds, then ×) and a body.
// isCurrent() turns false once the viewer is closed or replaced, so slow loads don't write into a newer one.
function openViewerShell(titleText, wide) {
    closeFileViewer();
    let containerElement;
    let isCurrent;
    if (sidePanelQuery.matches) {
        sidePanelElement.replaceChildren();
        const token = ++sidePanelToken;
        page.classList.add('side-open');
        containerElement = addElement(sidePanelElement, 'div', 'side-panel-inner cut');
        isCurrent = () => token === sidePanelToken && page.classList.contains('side-open');
    } else {
        closeSidePanel();
        const viewerBackdrop = addElement(document.body, 'div', 'file-viewer-backdrop');
        fileViewer = viewerBackdrop;
        containerElement = addElement(viewerBackdrop, 'div', 'file-viewer cut' + (wide ? ' artifact-viewer' : ''));
        viewerBackdrop.addEventListener('click', clickEvent => {
            if (clickEvent.target === viewerBackdrop) closeFileViewer();
        });
        isCurrent = () => fileViewer === viewerBackdrop;
    }
    containerElement.setAttribute('role', 'dialog');
    containerElement.setAttribute('aria-label', titleText);
    const headerElement = addElement(containerElement, 'div', 'file-viewer-header');
    const titleElement = addElement(headerElement, 'span', 'file-viewer-name mono', titleText);
    const actionsElement = addElement(headerElement, 'div', 'viewer-actions');
    const closeButton = addElement(headerElement, 'button', 'file-viewer-close', '×');
    closeButton.type = 'button';
    closeButton.setAttribute('aria-label', 'Close');
    closeButton.addEventListener('click', () => {
        if (!closeFileViewer()) closeSidePanel();
    });
    return { containerElement, headerElement, titleElement, actionsElement, isCurrent };
}

function addViewerLink(viewerShell, text, href, download) {
    const linkElement = addElement(viewerShell.actionsElement, 'a', 'turn-action artifact-link', text);
    if (href) linkElement.href = href;
    if (download !== undefined) linkElement.download = download;
    else {
        linkElement.target = '_blank';
        linkElement.rel = 'noopener noreferrer';
    }
    return linkElement;
}

// A picture or video (an attachment, a file she sent, a still she was shown), shown full-screen over the page like in
// other chat apps: the picture stays in the chat, this is only the closer look. A click anywhere (or Esc) closes it.
function openMediaViewer(mediaUrl, titleText, isVideo) {
    closeFileViewer();
    const viewerBackdrop = addElement(document.body, 'div', 'file-viewer-backdrop lightbox');
    fileViewer = viewerBackdrop;
    viewerBackdrop.setAttribute('role', 'dialog');
    viewerBackdrop.setAttribute('aria-label', titleText);
    const mediaElement = addElement(viewerBackdrop, isVideo ? 'video' : 'img', 'lightbox-media');
    if (isVideo) {
        mediaElement.controls = true;
        mediaElement.autoplay = true;
    } else {
        mediaElement.alt = titleText;
    }
    mediaElement.src = mediaUrl;
    const captionElement = addElement(viewerBackdrop, 'div', 'lightbox-caption mono');
    addElement(captionElement, 'span', null, titleText);
    const openLink = addElement(captionElement, 'a', null, 'OPEN ORIGINAL');
    openLink.href = mediaUrl;
    openLink.target = '_blank';
    openLink.rel = 'noopener noreferrer';
    viewerBackdrop.addEventListener('click', clickEvent => {
        // A video's own controls and the link keep working; any other click closes.
        if (clickEvent.target === openLink || (isVideo && clickEvent.target === mediaElement)) return;
        closeFileViewer();
    });
}

// A link to a picture that opens it full-screen instead of in a new tab (middle-click still opens a tab).
function openLinkInViewer(linkElement, titleText) {
    linkElement.addEventListener('click', clickEvent => {
        if (clickEvent.button !== 0 || clickEvent.ctrlKey || clickEvent.metaKey || clickEvent.shiftKey) return;
        clickEvent.preventDefault();
        openMediaViewer(linkElement.href, titleText, false);
    });
}

// The artifact viewer: the page running in a sandboxed frame (scripts only: no same origin, forms or top navigation,
// and the core also serves it with a CSP sandbox), or its code. Versions can be switched; OPEN shows it in a new tab.
async function openArtifactViewer(artifactId, versionNumber) {
    const viewerShell = openViewerShell('loading…', true);
    const { containerElement, titleElement, actionsElement, isCurrent } = viewerShell;
    const versionSelect = addElement(actionsElement, 'select', 'artifact-version mono');
    versionSelect.setAttribute('aria-label', 'Version');
    const previewButton = addElement(actionsElement, 'button', 'turn-action artifact-mode active', 'PREVIEW');
    previewButton.type = 'button';
    const codeButton = addElement(actionsElement, 'button', 'turn-action artifact-mode', 'CODE');
    codeButton.type = 'button';
    const openLink = addViewerLink(viewerShell, 'OPEN', null);
    const downloadLink = addViewerLink(viewerShell, 'DOWNLOAD', null, '');
    const frameElement = addElement(containerElement, 'iframe', 'artifact-frame');
    frameElement.setAttribute('sandbox', 'allow-scripts allow-downloads allow-modals allow-pointer-lock allow-popups');
    frameElement.setAttribute('allowfullscreen', '');
    frameElement.setAttribute('referrerpolicy', 'no-referrer');
    const codeBody = addElement(containerElement, 'pre', 'file-viewer-body artifact-code');
    const codeElement = addElement(codeBody, 'code', null, '');
    codeBody.hidden = true;

    let artifactRecord = null;
    try {
        const response = await fetch('/artifacts/' + encodeURIComponent(artifactId));
        if (!isCurrent()) return;
        if (!response.ok) {
            titleElement.textContent = "This artifact isn't stored on the core anymore.";
            frameElement.remove();
            return;
        }
        artifactRecord = await response.json();
    } catch (fetchError) {
        if (isCurrent()) titleElement.textContent = "Couldn't load the artifact: " + fetchError.message;
        return;
    }
    if (!isCurrent()) return;

    titleElement.textContent = artifactRecord.title;
    containerElement.setAttribute('aria-label', artifactRecord.title);
    for (const version of artifactRecord.versions) {
        const optionElement = addElement(versionSelect, 'option', null, 'V' + version.number + (version.number === artifactRecord.latestVersion ? ' · LATEST' : ''));
        optionElement.value = String(version.number);
    }
    let shownVersion = artifactRecord.versions.some(version => version.number === versionNumber) ? versionNumber : artifactRecord.latestVersion;
    let showingCode = false;
    let loadedCodeVersion = 0;

    async function showCode() {
        if (loadedCodeVersion === shownVersion) return;
        loadedCodeVersion = shownVersion;
        codeElement.textContent = 'loading…';
        try {
            const response = await fetch(artifactVersionUrl(artifactId, shownVersion, 'source'));
            const sourceText = response.ok ? await response.text() : "Couldn't load this version.";
            if (!isCurrent() || loadedCodeVersion !== shownVersion) return;
            if (highlightingAvailable && response.ok && sourceText.length <= maximumHighlightedCharacters) codeElement.innerHTML = hljs.highlight(sourceText, { language: 'xml' }).value;
            else codeElement.textContent = sourceText;
        } catch (fetchError) {
            codeElement.textContent = "Couldn't load this version: " + fetchError.message;
        }
    }

    function showVersion() {
        versionSelect.value = String(shownVersion);
        const viewUrl = artifactVersionUrl(artifactId, shownVersion, 'view');
        if (frameElement.getAttribute('src') !== viewUrl) frameElement.src = viewUrl;
        openLink.href = viewUrl;
        downloadLink.href = artifactVersionUrl(artifactId, shownVersion, 'source') + '?download=true';
        frameElement.hidden = showingCode;
        codeBody.hidden = !showingCode;
        previewButton.classList.toggle('active', !showingCode);
        codeButton.classList.toggle('active', showingCode);
        if (showingCode) showCode();
    }

    versionSelect.addEventListener('change', () => {
        shownVersion = Number(versionSelect.value);
        showVersion();
    });
    previewButton.addEventListener('click', () => {
        showingCode = false;
        showVersion();
    });
    codeButton.addEventListener('click', () => {
        showingCode = true;
        showVersion();
    });
    showVersion();
}

// While she's working, a new artifact (or a new version) opens beside the chat by itself, like Claude's.
// Only when the panel fits: on a narrow screen a pop-up appearing mid-reply would cover what she's writing.
function showNewArtifact(artifact) {
    if (sidePanelQuery.matches) openArtifactViewer(artifact.id, artifact.version);
}

function addToolStep(closureMessage, toolName, argumentsText, resultText, fullResultText) {
    const stepElement = addElement(closureMessage.workedDetails, 'div', 'tool-step');
    addElement(stepElement, 'span', 'tool-chip', toolName + (argumentsText ? ' ' + argumentsText : ''));
    addElement(stepElement, 'span', null, '\n→ ' + stripToolMarkers(resultText));
    const imageIds = parseToolImages(fullResultText ?? resultText);
    if (imageIds.length > 0) {
        const stillsRow = addElement(stepElement, 'div', 'tool-stills');
        for (const imageId of imageIds) {
            const stillLink = addElement(stillsRow, 'a', null);
            stillLink.href = '/uploads/' + encodeURIComponent(imageId) + '/raw';
            stillLink.target = '_blank';
            stillLink.rel = 'noopener';
            openLinkInViewer(stillLink, 'still');
            const stillImage = addElement(stillLink, 'img', null);
            stillImage.src = stillLink.href;
            stillImage.loading = 'lazy';
            stillImage.alt = 'still';
        }
    }
    closureMessage.toolCount++;
    updateWorkedSummary(closureMessage);
}

// A small, collapsed line in her reply where she used tools between two parts of it ("⋯ 3 tools"),
// so the reply reads in order. The full calls and results stay in the worked trail above.
// Calls in a row share one line; text she writes afterwards starts a new part of the reply below it.
function addToolMarker(closureMessage, toolName, beforeElement) {
    if (!closureMessage.openToolMarker) {
        const markerElement = beforeElement ? createElementBefore(beforeElement, 'details', 'tool-marker') : addElement(closureMessage.bodyElement, 'details', 'tool-marker');
        const summaryElement = addElement(markerElement, 'summary', 'mono');
        const listElement = addElement(markerElement, 'div', 'tool-marker-list mono');
        closureMessage.openToolMarker = { summaryElement, listElement, count: 0 };
    }
    const toolMarker = closureMessage.openToolMarker;
    toolMarker.count++;
    toolMarker.summaryElement.textContent = '⋯ ' + toolMarker.count + (toolMarker.count === 1 ? ' tool' : ' tools');
    addElement(toolMarker.listElement, 'div', null, toolName);
}

function addMemoryChip(closureMessage, memoryLine) {
    const chipElement = createElementBefore(closureMessage.workedDetails, 'span', 'memory-chip');
    addElement(chipElement, 'span', 'dot', '● ');
    chipElement.appendChild(document.createTextNode('RECALLED · ' + (memoryLine.length > 90 ? memoryLine.slice(0, 90) + '…' : memoryLine)));
}

function addCompactionSeparator(parentElement, summaryText, coveredMessageCount) {
    const separatorElement = addElement(parentElement, 'div', 'separator');
    separatorElement.setAttribute('role', 'separator');
    const separatorLabel = addElement(separatorElement, 'span', null, coveredMessageCount + ' EARLIER MESSAGES SUMMARIZED · ');
    const viewButton = addElement(separatorLabel, 'button', null, 'VIEW');
    viewButton.type = 'button';
    const summaryPanel = addElement(parentElement, 'div', 'summary-panel cut', summaryText || '(only old tool results were collapsed)');
    summaryPanel.hidden = true;
    viewButton.addEventListener('click', () => {
        summaryPanel.hidden = !summaryPanel.hidden;
        viewButton.textContent = summaryPanel.hidden ? 'VIEW' : 'HIDE';
    });
}

// ---------- edit any message, regenerate, versions ----------

function lastMessageElement(className) {
    const matchingElements = messagesElement.querySelectorAll('.message.' + className);
    return matchingElements.length > 0 ? matchingElements[matchingElements.length - 1] : null;
}

function canChangeLastTurn() {
    const lastUserElement = lastMessageElement('from-user');
    return lastUserElement !== null && !lastUserElement.classList.contains('summarized') && currentConversationId !== null;
}

// One of his messages can be edited when the core has it (it has an index) and it isn't in the compacted part.
// The last one can always be edited: if the core never kept it (a failed turn), the edit goes out as a new message.
function canEditMessage(userElement) {
    if (!userElement || userElement.classList.contains('summarized') || currentConversationId === null) return false;
    return userElement === lastMessageElement('from-user') || Number.isInteger(userElement.coreIndex);
}

function refreshTurnActions() {
    messagesElement.querySelectorAll('.turn-actions, .switcher-edit').forEach(actionElement => actionElement.remove());
    const locked = Boolean(activeTurnController) || compactionInProgress;
    messagesElement.querySelectorAll('.variant-switcher button').forEach(arrowButton => { arrowButton.disabled = locked || arrowButton.dataset.edge === 'true'; });
    if (!canChangeLastTurn() || locked) return;

    const busy = !modelReady;
    const lastUserMessage = lastMessageElement('from-user');
    for (const userElement of messagesElement.querySelectorAll('.message.from-user')) {
        if (!canEditMessage(userElement) || userElement.querySelector('.inline-editor')) continue;
        // EDIT goes on the arrows' line when there is one; on earlier messages it only shows on hover, like other chat apps.
        const hoverClass = userElement === lastUserMessage ? '' : ' hover-only';
        const switcherElement = userElement.querySelector('.variant-switcher');
        const editRow = switcherElement || addElement(userElement.querySelector('.message-body'), 'div', 'turn-actions' + hoverClass);
        const editButton = addElement(editRow, 'button', 'turn-action' + (switcherElement ? ' switcher-edit' + hoverClass : ''), '✎ EDIT');
        editButton.type = 'button';
        editButton.disabled = busy;
        editButton.title = 'Edit this message and get a new reply. The old version is kept: switch with ◀ ▶.';
        editButton.addEventListener('click', () => startInlineEdit(userElement));
    }

    const lastUserElement = lastMessageElement('from-user');
    const lastClosureElement = lastMessageElement('from-closure');
    // A reply the core never kept (it failed) has RETRY instead.
    if (lastClosureElement && lastUserElement.keptOnCore && lastClosureElement.compareDocumentPosition(lastUserElement) & Node.DOCUMENT_POSITION_PRECEDING) {
        const regenerateRow = addElement(lastClosureElement.querySelector('.message-body'), 'div', 'turn-actions');
        const regenerateButton = addElement(regenerateRow, 'button', 'turn-action', '↻ REGENERATE');
        regenerateButton.type = 'button';
        regenerateButton.disabled = busy;
        regenerateButton.title = 'Ask again. This reply is kept as another version: switch with ◀ ▶ on your message.';
        regenerateButton.addEventListener('click', () => regenerateLastTurn(null));
    }
}

// ↑ in the empty box: edit the last message in place.
function startEditingLastMessage() {
    if (!canChangeLastTurn() || activeTurnController || compactionInProgress) return;
    startInlineEdit(lastMessageElement('from-user'));
}

// The message's text becomes a box with SEND / CANCEL. Ctrl+Enter or Enter sends, Esc cancels.
function startInlineEdit(userElement) {
    if (!canEditMessage(userElement) || activeTurnController || compactionInProgress) return;
    messagesElement.querySelectorAll('.inline-editor').forEach(openEditor => openEditor.cancelEdit());
    const bodyElement = userElement.querySelector('.message-body');
    const textElement = bodyElement.querySelector('.text.user');
    const editorElement = textElement ? createElementBefore(textElement, 'div', 'inline-editor') : addElement(bodyElement, 'div', 'inline-editor');
    if (textElement) textElement.hidden = true;
    bodyElement.querySelectorAll('.turn-actions, .switcher-edit').forEach(actionElement => actionElement.remove());
    const editorInput = addElement(editorElement, 'textarea', 'inline-editor-input');
    editorInput.value = userElement.messageText || '';
    editorInput.rows = 1;
    const editorButtons = addElement(editorElement, 'div', 'inline-editor-buttons');
    const hintElement = addElement(editorButtons, 'span', 'inline-editor-hint mono', 'Enter sends · Esc cancels · the old version is kept');
    hintElement.title = 'Everything after this message is replaced by the new reply; switch back with ◀ ▶';
    const cancelButton = addElement(editorButtons, 'button', 'turn-action', 'CANCEL');
    cancelButton.type = 'button';
    const saveButton = addElement(editorButtons, 'button', 'turn-action send-edit', 'SEND');
    saveButton.type = 'button';

    function fitEditor() {
        editorInput.style.height = 'auto';
        editorInput.style.height = Math.min(editorInput.scrollHeight + 2, 400) + 'px';
    }
    function cancelEdit() {
        editorElement.remove();
        if (textElement) textElement.hidden = false;
        refreshTurnActions();
    }
    function saveEdit() {
        const editedText = editorInput.value.trim();
        if (!editedText || activeTurnController || compactionInProgress || !modelReady) return;
        editorElement.remove();
        if (textElement) textElement.hidden = false;
        resendEditedMessage(userElement, editedText);
    }
    editorElement.cancelEdit = cancelEdit;
    cancelButton.addEventListener('click', cancelEdit);
    saveButton.addEventListener('click', saveEdit);
    editorInput.addEventListener('input', fitEditor);
    editorInput.addEventListener('keydown', keyEvent => {
        if (keyEvent.key === 'Escape') {
            keyEvent.preventDefault();
            keyEvent.stopPropagation();
            cancelEdit();
        } else if (keyEvent.key === 'Enter' && !keyEvent.shiftKey && !keyEvent.isComposing) {
            keyEvent.preventDefault();
            saveEdit();
        }
    });
    fitEditor();
    editorInput.focus();
    editorInput.setSelectionRange(editorInput.value.length, editorInput.value.length);
}

// Sends an edited message as a new version of it: the page drops it and everything after, the core stashes the old
// version and runs the new one. The last message goes through regenerateLastTurn (which also handles one the core never kept).
function resendEditedMessage(userElement, editedText) {
    if (userElement === lastMessageElement('from-user')) {
        regenerateLastTurn(editedText);
        return;
    }
    const attachments = userElement.attachments;
    const editIndex = userElement.coreIndex;
    while (userElement.nextSibling) userElement.nextSibling.remove();
    userElement.remove();
    sendMessage(editedText, attachments, { regenerate: true, editedText, editIndex });
}

function stopEditingLastMessage(clearInput) {
    editingLastMessage = false;
    editBanner.hidden = true;
    if (clearInput) {
        messageInput.value = '';
        resizeMessageInput();
    }
    updateFormState();
}

// Removes the last turn from the page and asks the core to run it again as a new version; with editedText, it's an edit.
// A failed turn was never kept on the core, so there's nothing to replace there: it goes out as a new message.
function regenerateLastTurn(editedText) {
    if (!canChangeLastTurn() || activeTurnController || compactionInProgress || !modelReady) return;
    const lastUserElement = lastMessageElement('from-user');
    const messageText = editedText !== null ? editedText : lastUserElement.messageText;
    const attachments = lastUserElement.attachments;
    const replacesCoreTurn = lastUserElement.keptOnCore === true;
    while (lastUserElement.nextSibling) lastUserElement.nextSibling.remove();
    lastUserElement.remove();
    sendMessage(messageText, attachments, replacesCoreTurn ? { regenerate: true, editedText } : undefined);
}

// ◀ 2/3 ▶ under a message with more than one version. Switching shows that version and everything that followed it.
function addVariantSwitcher(userElement, conversationId, messageIndex, activeVariant, variantCount) {
    if (variantCount < 2) return;
    const switcherElement = addElement(userElement.querySelector('.message-body'), 'div', 'variant-switcher mono');
    const previousButton = addElement(switcherElement, 'button', null, '◀');
    previousButton.type = 'button';
    previousButton.title = 'Previous version';
    addElement(switcherElement, 'span', 'variant-count', (activeVariant + 1) + ' / ' + variantCount);
    const nextButton = addElement(switcherElement, 'button', null, '▶');
    nextButton.type = 'button';
    nextButton.title = 'Next version';
    previousButton.dataset.edge = String(activeVariant === 0);
    nextButton.dataset.edge = String(activeVariant === variantCount - 1);
    previousButton.disabled = activeVariant === 0;
    nextButton.disabled = activeVariant === variantCount - 1;
    previousButton.addEventListener('click', () => switchVariant(conversationId, messageIndex, activeVariant - 1, userElement));
    nextButton.addEventListener('click', () => switchVariant(conversationId, messageIndex, activeVariant + 1, userElement));
}

async function switchVariant(conversationId, messageIndex, variantIndex, userElement) {
    if (activeTurnController || compactionInProgress) return;
    // Keep the switched message where it is on screen, instead of jumping to the end of the chat.
    const offsetFromTop = userElement.getBoundingClientRect().top;
    try {
        const response = await fetch('/chats/' + encodeURIComponent(conversationId) + '/messages/' + messageIndex + '/variant', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ variant: variantIndex }),
        });
        if (!response.ok) throw new Error(await readErrorText(response));
    } catch (switchError) {
        await showNotice("COULDN'T SWITCH", switchError.message);
        return;
    }
    if (conversationId !== currentConversationId) return;
    await loadConversation(conversationId, { keepScroll: true });
    const switchedElement = [...messagesElement.querySelectorAll('.message.from-user')].find(element => element.coreIndex === messageIndex);
    if (switchedElement) window.scrollBy(0, switchedElement.getBoundingClientRect().top - offsetFromTop);
    refreshChatList();
}

// ---------- context and readouts ----------

function showContext(contextTokens, contextLimit, contextSplit) {
    const meters = document.querySelectorAll('[data-context-meter]');
    const texts = document.querySelectorAll('[data-context-text]');
    const usedFraction = contextLimit && contextTokens ? Math.min(1, contextTokens / contextLimit) : 0;
    const split = contextSplit || (contextTokens ? { system: 0, memory: 0, chat: contextTokens } : { system: 0, memory: 0, chat: 0 });

    for (const meter of meters) {
        const segmentWidths = {
            system: contextLimit ? split.system / contextLimit * 100 : 0,
            memory: contextLimit ? split.memory / contextLimit * 100 : 0,
            chat: contextLimit ? split.chat / contextLimit * 100 : 0,
        };
        for (const [segmentName, widthPercent] of Object.entries(segmentWidths)) {
            meter.querySelector('.context-segment.' + segmentName).style.width = Math.min(100, widthPercent).toFixed(1) + '%';
        }
        meter.classList.toggle('near-compaction', usedFraction >= compactionStartFraction * 0.85);
    }

    const totalText = contextLimit ? (contextTokens ? formatTokens(contextTokens) : '—') + ' / ' + formatTokens(contextLimit) : '—';
    texts.forEach(textElement => { textElement.textContent = totalText; });
    document.getElementById('readoutContextSystem').textContent = contextSplit ? '≈' + formatTokens(contextSplit.system) : '—';
    document.getElementById('readoutContextMemory').textContent = contextSplit ? '≈' + formatTokens(contextSplit.memory) : '—';
    document.getElementById('readoutContextChat').textContent = contextSplit ? '≈' + formatTokens(contextSplit.chat) : '—';
}

function showReplyStatistics(statistics) {
    const readoutValues = {
        readoutPrompt: statistics && statistics.promptTokens !== null ? statistics.promptTokens.toLocaleString() : '—',
        readoutCached: statistics && statistics.cachedTokens !== null ? statistics.cachedTokens.toLocaleString() + (statistics.promptTokens ? ' (' + Math.round(statistics.cachedTokens / statistics.promptTokens * 100) + '%)' : '') : '—',
        readoutGenerated: statistics ? statistics.generatedTokens.toLocaleString() : '—',
        readoutReplySpeed: statistics && statistics.tokensPerSecond ? statistics.tokensPerSecond.toFixed(1) + ' t/s' : '—',
        readoutTime: statistics ? statistics.seconds.toFixed(1) + ' s' : '—',
        readoutCalls: statistics ? String(statistics.modelCalls) : '—',
    };
    for (const [elementId, valueText] of Object.entries(readoutValues)) {
        document.getElementById(elementId).textContent = valueText;
    }
}

function resetTurnReadout() {
    document.getElementById('readoutTurnEmpty').hidden = false;
    document.getElementById('readoutTurnEmpty').textContent = 'nothing recalled, saved or used';
    document.getElementById('readoutMemories').replaceChildren();
    document.getElementById('readoutTools').replaceChildren();
}

function addTurnMemory(memoryText, wasSaved) {
    document.getElementById('readoutTurnEmpty').hidden = true;
    const memoryItem = addElement(document.getElementById('readoutMemories'), 'li', wasSaved ? 'saved' : null, (wasSaved ? 'SAVED · ' : 'RECALLED · ') + memoryText);
    memoryItem.title = memoryText;
}

function addTurnMemoryChange(memoryChange) {
    document.getElementById('readoutTurnEmpty').hidden = true;
    const labelText = memoryChange.isForget ? 'FORGOT · ' : 'CHANGED · ';
    const memoryItem = addElement(document.getElementById('readoutMemories'), 'li', 'saved', labelText + memoryChange.memoryText);
    memoryItem.title = memoryChange.memoryText;
}

function addTurnTool(toolName) {
    document.getElementById('readoutTurnEmpty').hidden = true;
    addElement(document.getElementById('readoutTools'), 'span', 'tool-chip', toolName);
}

// ---------- chat list, search, rename, delete ----------

function showTitle(titleText) {
    identityLine.textContent = titleText || 'new chat';
}

function applyChatFilter() {
    const searchText = chatSearchInput.value.trim().toLowerCase();
    let visibleEntries = 0;
    let groupLabel = null;
    let groupHasVisibleEntry = false;
    for (const listItem of chatListElement.children) {
        if (listItem.classList.contains('group-label')) {
            if (groupLabel) groupLabel.hidden = !groupHasVisibleEntry;
            groupLabel = listItem;
            groupHasVisibleEntry = false;
            continue;
        }
        if (!listItem.classList.contains('chat-entry')) continue;
        const matches = searchText.length === 0 || (listItem.chatTitle || '').toLowerCase().includes(searchText);
        listItem.hidden = !matches;
        if (matches) {
            visibleEntries++;
            groupHasVisibleEntry = true;
        }
    }
    if (groupLabel) groupLabel.hidden = !groupHasVisibleEntry;

    let emptyNote = chatListElement.querySelector('.list-empty');
    if (visibleEntries === 0 && !emptyNote) emptyNote = addElement(chatListElement, 'div', 'list-empty');
    if (emptyNote) {
        emptyNote.hidden = visibleEntries > 0;
        emptyNote.textContent = searchText ? 'no chat titles match' : 'no chats yet';
    }
}

async function refreshChatList() {
    if (renameInProgress) return;
    let chatSummaries;
    try {
        const response = await fetch('/chats');
        if (!response.ok) return;
        chatSummaries = await response.json();
    } catch {
        return;
    }

    const listFragment = document.createDocumentFragment();
    let currentGroup = null;
    for (const chatSummary of chatSummaries) {
        const isToday = new Date(chatSummary.updatedAt).toDateString() === new Date().toDateString();
        const groupName = isToday ? 'TODAY' : 'EARLIER';
        if (groupName !== currentGroup) {
            addElement(listFragment, 'div', 'group-label mono', groupName);
            currentGroup = groupName;
        }

        const isOpenChat = chatSummary.id === currentConversationId;
        const chatEntry = addElement(listFragment, 'div', 'chat-entry' + (isOpenChat ? ' active' : ''));
        chatEntry.chatTitle = chatSummary.title || 'untitled';
        chatEntry.setAttribute('role', 'button');
        chatEntry.tabIndex = 0;
        if (isOpenChat) chatEntry.title = 'Double-click to rename';
        addElement(chatEntry, 'span', 'chat-title', chatEntry.chatTitle);
        addElement(chatEntry, 'span', 'chat-meta', chatSummary.messageCount + ' msg · ' + formatWhen(chatSummary.updatedAt) + (chatSummary.compacted ? ' · compacted' : ''));

        const exportLink = addElement(chatEntry, 'a', 'chat-delete chat-export', '⤓');
        exportLink.href = '/chats/' + encodeURIComponent(chatSummary.id) + '/export';
        exportLink.download = '';
        exportLink.title = 'Download this chat as Markdown';
        exportLink.setAttribute('aria-label', 'Download ' + chatEntry.chatTitle + ' as Markdown');
        exportLink.addEventListener('click', clickEvent => clickEvent.stopPropagation());

        const deleteButton = addElement(chatEntry, 'button', 'chat-delete', '×');
        deleteButton.type = 'button';
        deleteButton.title = 'Delete this chat';
        deleteButton.setAttribute('aria-label', 'Delete ' + chatEntry.chatTitle);
        deleteButton.addEventListener('click', clickEvent => {
            clickEvent.stopPropagation();
            deleteChat(chatSummary);
        });

        // Clicking the open chat does nothing, so the first click of a double-click doesn't rebuild the list under the rename box.
        chatEntry.addEventListener('click', () => {
            if (!isOpenChat) openConversation(chatSummary.id);
        });
        chatEntry.addEventListener('keydown', keyEvent => {
            if (keyEvent.target === chatEntry && (keyEvent.key === 'Enter' || keyEvent.key === ' ')) {
                keyEvent.preventDefault();
                if (!isOpenChat) openConversation(chatSummary.id);
            }
        });
        chatEntry.addEventListener('dblclick', () => {
            if (isOpenChat) startRename(chatEntry, chatSummary);
        });
        if (isOpenChat) showTitle(chatSummary.title);
    }
    chatListElement.replaceChildren(listFragment);
    applyChatFilter();
}

function startRename(chatEntry, chatSummary) {
    const titleElement = chatEntry.querySelector('.chat-title');
    if (!titleElement || renameInProgress) return;
    renameInProgress = true;
    const renameInput = document.createElement('input');
    renameInput.className = 'rename-input';
    renameInput.value = chatSummary.title || '';
    renameInput.maxLength = 60;
    titleElement.replaceWith(renameInput);
    renameInput.focus();
    renameInput.select();

    let renameFinished = false;
    async function finishRename(saveTitle) {
        if (renameFinished) return;
        renameFinished = true;
        renameInProgress = false;
        const newTitle = renameInput.value.trim();
        if (saveTitle && newTitle && newTitle !== chatSummary.title) {
            await fetch('/chats/' + chatSummary.id + '/title', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ title: newTitle }),
            });
        }
        refreshChatList();
    }

    renameInput.addEventListener('click', clickEvent => clickEvent.stopPropagation());
    renameInput.addEventListener('dblclick', clickEvent => clickEvent.stopPropagation());
    renameInput.addEventListener('keydown', keyEvent => {
        keyEvent.stopPropagation();
        if (keyEvent.key === 'Enter') finishRename(true);
        if (keyEvent.key === 'Escape') finishRename(false);
    });
    renameInput.addEventListener('blur', () => finishRename(true));
}

async function deleteChat(chatSummary) {
    const confirmed = await showDialog({
        title: 'DELETE CHAT',
        message: "This deletes the whole chat from rhodes.db. It can't be undone.",
        detail: chatSummary.title || 'untitled',
        confirmText: 'DELETE',
        cancelText: 'CANCEL',
        danger: true,
    });
    if (!confirmed) return;
    const response = await fetch('/chats/' + chatSummary.id, { method: 'DELETE' });
    if (!response.ok && response.status !== 404) {
        await showNotice("COULDN'T DELETE", await readErrorText(response));
        return;
    }
    if (chatSummary.id === currentConversationId) startNewChat();
    else refreshChatList();
}

function startNewChat() {
    if (activeTurnController || compactionInProgress) return;
    closeSidePanel();
    storeConversationId(null);
    stopEditingLastMessage(false);
    restoreDraft();
    reviewPickedForNewChat = false;
    showReviewSetting(reviewDefault);
    autoApprovePickedForNewChat = false;
    showAutoApproveSetting(false);
    talkToPickedForNewChat = false;
    showTalkToSetting('a');
    messagesElement.replaceChildren();
    showTitle(null);
    showContext(null, null, null);
    showReplyStatistics(null);
    refreshChatList();
    closeDrawers();
    updateJumpButton();
    messageInput.focus();
}

// ---------- loading a chat (built off-screen, swapped in at once) ----------

async function fetchConversationView(conversationId) {
    const response = await fetch('/chats/' + conversationId);
    return response.ok ? await response.json() : null;
}

function buildConversationView(conversationView) {
    const newMessagesContainer = document.createElement('div');
    const summaryBoundary = conversationView.summaryCoversThrough;
    let separatorPlaced = summaryBoundary === 0;
    let closureMessage = null;
    let lastStatistics = null;

    for (let messagePosition = 0; messagePosition < conversationView.messages.length; messagePosition++) {
        const displayMessage = conversationView.messages[messagePosition];
        const nextMessage = conversationView.messages[messagePosition + 1];
        if (!separatorPlaced && displayMessage.index >= summaryBoundary) {
            addCompactionSeparator(newMessagesContainer, conversationView.summary, summaryBoundary);
            separatorPlaced = true;
            closureMessage = null;
        }
        const isSummarized = displayMessage.index < summaryBoundary;
        if (displayMessage.role === 'user') {
            const userMessage = createUserMessage(newMessagesContainer, displayMessage.text, displayMessage.attachments, displayMessage.sentAt, isSummarized);
            addPinButton(userMessage.messageElement, conversationView.id, displayMessage.index, displayMessage.pinned);
            userMessage.messageElement.keptOnCore = true;
            userMessage.messageElement.coreIndex = displayMessage.index;
            if (!isSummarized) addVariantSwitcher(userMessage.messageElement, conversationView.id, displayMessage.index, displayMessage.activeVariant || 0, displayMessage.variantCount || 0);
            closureMessage = null;
            continue;
        }
        if (!closureMessage) closureMessage = createClosureMessage(newMessagesContainer, isSummarized);
        if (displayMessage.role === 'tool') {
            const toolName = displayMessage.toolName || 'tool';
            const shownResult = stripToolMarkers(displayMessage.text);
            addToolStep(closureMessage, toolName, '', shownResult.length > 300 ? shownResult.slice(0, 300) + '…' : shownResult, displayMessage.text);
            if (!toolName.startsWith('handy · ')) addToolMarker(closureMessage, toolName, null);
            for (const sentFile of parseSentFiles(displayMessage.text)) {
                closureMessage.openToolMarker = null;
                addSentFileCard(closureMessage, sentFile, null);
            }
            for (const artifact of parseArtifacts(displayMessage.text)) {
                closureMessage.openToolMarker = null;
                addArtifactCard(closureMessage, artifact, null);
            }
            const memoryChange = parseMemoryChange(toolName, displayMessage.text);
            if (memoryChange) addMemoryChangeChip(closureMessage, memoryChange);
        } else if (displayMessage.role === 'assistant') {
            if (displayMessage.reasoning) {
                closureMessage.thinkingText.textContent += (closureMessage.thinkingText.textContent ? '\n\n' : '') + displayMessage.reasoning;
                updateWorkedSummary(closureMessage);
            }
            // Everything she writes as text is part of her reply, also what she wrote before a tool call:
            // each step's text is shown in order, with the tool calls between them collapsed. Only the last part gets
            // the PIN button (it's the message that's kept word for word when pinned).
            const isTextBeforeTools = nextMessage && nextMessage.role === 'tool';
            if (displayMessage.text) {
                createAnswer(closureMessage.bodyElement, null, displayMessage.text);
                closureMessage.openToolMarker = null;
                if (!isTextBeforeTools) addPinButton(closureMessage.messageElement, conversationView.id, displayMessage.index, displayMessage.pinned);
            }
            if (displayMessage.questions) {
                const isAnswered = conversationView.messages.slice(messagePosition + 1).some(laterMessage => laterMessage.role === 'user');
                addQuestionCard(closureMessage, displayMessage.questions, isAnswered);
            }
            if (displayMessage.answeredBy) showSpeaker(closureMessage, displayMessage.answeredBy);
            if (displayMessage.sentAt) showSentTime(closureMessage.sentTimeElement, displayMessage.sentAt);
            if (displayMessage.statistics) {
                closureMessage.metaLine.textContent = describeStatistics(displayMessage.statistics, '');
                lastStatistics = displayMessage.statistics;
            }
        }
    }
    if (!separatorPlaced) addCompactionSeparator(newMessagesContainer, conversationView.summary, summaryBoundary);
    return { newMessagesContainer, lastStatistics };
}

// options.keepScroll leaves the page where it is (switching versions, redrawing after an edit);
// otherwise the chat opens where it was last left, or at the end.
async function loadConversation(conversationId, options) {
    const keptScrollY = window.scrollY;
    const conversationView = await fetchConversationView(conversationId);
    if (!conversationView) {
        storeConversationId(null);
        messagesElement.replaceChildren();
        showTitle(null);
        showContext(null, null, null);
        return;
    }
    const { newMessagesContainer, lastStatistics } = buildConversationView(conversationView);
    messagesElement.replaceChildren(...newMessagesContainer.childNodes);
    reviewPickedForNewChat = false;
    showReviewSetting(conversationView.reviewMode);
    autoApprovePickedForNewChat = false;
    showAutoApproveSetting(Boolean(conversationView.autoApprove));
    talkToPickedForNewChat = false;
    showTalkToSetting(conversationView.talkTo === 'b' ? 'b' : 'a');
    showTitle(conversationView.title);
    showContext(conversationView.contextTokens, conversationView.contextLimit, conversationView.contextSplit);
    showReplyStatistics(lastStatistics);
    refreshTurnActions();
    if (options && options.keepScroll) {
        window.scrollTo(0, keptScrollY);
        updateJumpButton();
    } else {
        restoreScrollPosition(conversationId);
    }
    if (!activeTurnController) watchRunningTurn(conversationId);
}

// ---------- stopping, and coming back to a reply that's still running ----------

// Leaving the page no longer stops a turn (the core finishes and saves it), so Stop has to tell the core.
function requestStop(conversationId) {
    fetch('/chats/' + encodeURIComponent(conversationId) + '/stop', { method: 'POST' }).catch(() => { });
}

function stopActiveTurn() {
    if (!activeTurnController) return;
    disarmStopConfirmation();
    if (!activeTurnConversationId) {
        // The core hasn't said which chat this is yet (a brand-new chat); stop as soon as it does.
        stopRequestedEarly = true;
        return;
    }
    requestStop(activeTurnConversationId);
    activeTurnController.abort();
}

// The first Esc mid-turn asks first, so a stray key can't cut off a long reply; the second one — or the banner's STOP
// NOW — stops it for real. The banner disarms itself after a few seconds so it never lingers over an idle composer.
function armStopConfirmation() {
    stopArmed = true;
    stopConfirmBanner.hidden = false;
    clearTimeout(stopConfirmTimer);
    stopConfirmTimer = setTimeout(disarmStopConfirmation, 6000);
}

function disarmStopConfirmation() {
    stopArmed = false;
    stopConfirmBanner.hidden = true;
    clearTimeout(stopConfirmTimer);
    stopConfirmTimer = null;
}

// The keyboard shortcuts sheet ("?" or the composer's hint), built from the dialog pieces so it looks native.
const keyboardShortcuts = [
    ['Enter', 'send the message'],
    ['Shift+Enter', 'a new line'],
    ['↑', 'edit your last message, from an empty box'],
    ['Esc', 'close the open viewer or panel · back out of an edit'],
    ['Esc Esc', 'stop her mid-reply — the first Esc only asks'],
    ['?', 'open this list'],
];

function openShortcutsOverlay() {
    if (shortcutsOverlayBackdrop) return;
    shortcutsOverlayFocusBeforeOpen = document.activeElement;
    const overlayBackdrop = addElement(document.body, 'div', 'dialog-backdrop');
    shortcutsOverlayBackdrop = overlayBackdrop;
    const overlayPanel = addElement(overlayBackdrop, 'div', 'dialog cut shortcuts-dialog');
    overlayPanel.setAttribute('role', 'dialog');
    overlayPanel.setAttribute('aria-modal', 'true');
    const titleElement = addElement(overlayPanel, 'div', 'dialog-title label', 'KEYBOARD');
    titleElement.id = 'shortcutsTitle';
    overlayPanel.setAttribute('aria-labelledby', 'shortcutsTitle');
    const shortcutList = addElement(overlayPanel, 'dl', 'shortcuts-list');
    for (const [keys, meaning] of keyboardShortcuts) {
        addElement(shortcutList, 'dt', null, keys);
        addElement(shortcutList, 'dd', null, meaning);
    }
    const buttonRow = addElement(overlayPanel, 'div', 'dialog-buttons');
    const closeButton = addElement(buttonRow, 'button', 'dialog-button primary cut-small label', 'CLOSE');
    closeButton.type = 'button';
    closeButton.addEventListener('click', closeShortcutsOverlay);
    overlayBackdrop.addEventListener('click', clickEvent => {
        if (clickEvent.target === overlayBackdrop) closeShortcutsOverlay();
    });
    closeButton.focus();
}

function closeShortcutsOverlay() {
    if (!shortcutsOverlayBackdrop) return;
    shortcutsOverlayBackdrop.remove();
    shortcutsOverlayBackdrop = null;
    if (shortcutsOverlayFocusBeforeOpen && shortcutsOverlayFocusBeforeOpen.focus) shortcutsOverlayFocusBeforeOpen.focus();
    shortcutsOverlayFocusBeforeOpen = null;
}

async function fetchTurnState(conversationId) {
    try {
        const response = await fetch('/chats/' + encodeURIComponent(conversationId) + '/turn');
        return response.ok ? await response.json() : { running: false };
    } catch {
        return { running: false };
    }
}

// The page came back to a chat whose reply is still being written on the core (a reload, or a turn ShapBot started):
// the turn so far is replayed from the core and then streams live, exactly like a reply sent from this page.
async function watchRunningTurn(conversationId) {
    if (waitingForTurnConversationId === conversationId) return;
    let turnState = await fetchTurnState(conversationId);
    if (!turnState.running || currentConversationId !== conversationId || activeTurnController) return;
    waitingForTurnConversationId = conversationId;
    updateFormState();
    try {
        // The turn's message lands a moment after it starts (a regenerate takes the old reply out first).
        while (turnState.running && turnState.startIndex == null && currentConversationId === conversationId) {
            await new Promise(resolve => setTimeout(resolve, 300));
            turnState = await fetchTurnState(conversationId);
        }
        if (!turnState.running || currentConversationId !== conversationId || activeTurnController) {
            if (currentConversationId === conversationId && !activeTurnController) await loadConversation(conversationId);
            return;
        }
        const conversationView = await fetchConversationView(conversationId);
        if (!conversationView || currentConversationId !== conversationId || activeTurnController) return;
        // Everything before the turn as usual; the turn itself is drawn from its events.
        const turnMessage = conversationView.messages.find(displayMessage => displayMessage.index === turnState.startIndex && displayMessage.role === 'user');
        conversationView.messages = conversationView.messages.filter(displayMessage => displayMessage.index < turnState.startIndex);
        const { newMessagesContainer } = buildConversationView(conversationView);
        messagesElement.replaceChildren(...newMessagesContainer.childNodes);
        waitingForTurnConversationId = null;
        await sendMessage(turnMessage ? turnMessage.text : '', turnMessage && turnMessage.attachments ? turnMessage.attachments : [], { watch: true, conversationId, sentAt: turnMessage ? turnMessage.sentAt : null });
    } finally {
        if (waitingForTurnConversationId === conversationId) waitingForTurnConversationId = null;
        updateFormState();
    }
}

async function openConversation(conversationId) {
    if (activeTurnController && activeTurnIsWatch) {
        // Only stops watching; the turn carries on on the core.
        activeTurnController.abort();
        activeTurnController = null;
    }
    if (activeTurnController || compactionInProgress) return;
    closeSidePanel();
    stopEditingLastMessage(true);
    storeConversationId(conversationId);
    restoreDraft();
    closeDrawers();
    await loadConversation(conversationId);
    refreshChatList();
}

// ---------- form state ----------

function resizeMessageInput() {
    messageInput.style.height = 'auto';
    messageInput.style.height = Math.min(messageInput.scrollHeight + 2, 260) + 'px';
}

function updateFormState() {
    const uploadsRunning = pendingAttachments.some(attachment => attachment.status === 'uploading');
    messageInput.disabled = compactionInProgress;
    attachButton.disabled = compactionInProgress || editingLastMessage;
    sendButton.disabled = compactionInProgress || !modelReady || activeTurnController !== null || waitingForTurnConversationId !== null || uploadsRunning;
    sendButton.textContent = editingLastMessage ? 'RESEND' : 'SEND';
    stopButton.hidden = activeTurnController === null;
    if (activeTurnController === null) disarmStopConfirmation();
    document.title = activeTurnController ? '● Closure is writing…' : unreadReply ? '✓ Closure replied' : baseDocumentTitle;
    refreshTurnActions();
}

function showCompaction(progressText) {
    compactionInProgress = true;
    compactionBar.hidden = false;
    compactionText.textContent = progressText;
    updateFormState();
}

function hideCompaction() {
    compactionInProgress = false;
    compactionBar.hidden = true;
    updateFormState();
}

// ---------- model status ----------

function showModelStatus(state, detail, tokensPerSecond) {
    modelChip.dataset.state = state;
    modelChip.textContent = describeModelChip(state, tokensPerSecond);
    modelChip.title = detail || '';

    document.getElementById('readoutCore').textContent = state === 'unreachable' ? 'offline' : 'online';
    document.getElementById('readoutModel').textContent = state === 'unreachable' ? '—' : state;
    document.getElementById('readoutModel').title = detail || '';
    document.getElementById('readoutSpeed').textContent = tokensPerSecond ? tokensPerSecond.toFixed(1) + ' t/s' : '—';

    const wasReady = modelReady;
    modelReady = state === 'online';
    modelBanner.hidden = modelReady;
    modelBanner.classList.toggle('loading', state === 'loading');
    const bannerTexts = {
        loading: "Closure's model is loading. Sending comes back on its own when it's ready.",
        offline: "Closure's model server isn't reachable (" + detail + "). You can keep typing; sending comes back on its own.",
        unreachable: "Can't reach the Rhodes core. Is it running?",
    };
    modelBanner.textContent = bannerTexts[state] || '';
    if (wasReady !== modelReady) updateFormState();
    else sendButton.disabled = compactionInProgress || !modelReady || activeTurnController !== null || pendingAttachments.some(attachment => attachment.status === 'uploading');
}

// ---------- attachments ----------

function renderPendingAttachments() {
    pendingAttachmentsElement.hidden = pendingAttachments.length === 0;
    const chipsFragment = document.createDocumentFragment();
    for (const attachment of pendingAttachments) {
        const chipElement = addElement(chipsFragment, 'span', 'attachment-chip ' + attachment.status);
        addFileName(chipElement, attachment);
        const sizeTexts = { uploading: isVideoAttachment(attachment) || /\.(mp4|mkv|webm|mov|avi|m4v|flv|wmv|mpg|mpeg|ts)$/i.test(attachment.fileName || '') ? 'UPLOADING · TAKING STILLS…' : 'UPLOADING…', ready: isVideoAttachment(attachment) ? 'VIDEO · ' + formatTokens(attachment.estimatedTokens || 0) + ' TOK + STILLS' : isImageAttachment(attachment) ? 'IMAGE' : isUnreadableAttachment(attachment) ? unreadableLabel(attachment) : formatTokens(attachment.estimatedTokens || 0) + ' TOK', error: attachment.errorText };
        addElement(chipElement, 'span', 'file-size', sizeTexts[attachment.status]);
        const removeButton = addElement(chipElement, 'button', 'chip-remove', '×');
        removeButton.type = 'button';
        removeButton.setAttribute('aria-label', 'Remove ' + attachment.fileName);
        removeButton.addEventListener('click', () => {
            pendingAttachments = pendingAttachments.filter(otherAttachment => otherAttachment !== attachment);
            renderPendingAttachments();
        });
    }
    pendingAttachmentsElement.replaceChildren(chipsFragment);
    updateFormState();
}

async function uploadFiles(files) {
    for (const file of files) {
        const attachment = { fileName: file.name, status: 'uploading' };
        pendingAttachments.push(attachment);
        renderPendingAttachments();

        const formData = new FormData();
        formData.append('file', file);
        try {
            const response = await fetch('/uploads', { method: 'POST', body: formData });
            if (response.ok) {
                const uploadRecord = await response.json();
                Object.assign(attachment, { status: 'ready', id: uploadRecord.id, fileName: uploadRecord.fileName, estimatedTokens: uploadRecord.estimatedTokens, kind: uploadRecord.kind });
            } else {
                Object.assign(attachment, { status: 'error', errorText: await readErrorText(response) });
            }
        } catch (uploadError) {
            Object.assign(attachment, { status: 'error', errorText: uploadError.message });
        }
        renderPendingAttachments();
    }
}

// ---------- tab title and notifications ----------

function askForNotificationsOnce() {
    if (typeof Notification === 'undefined' || !window.isSecureContext || Notification.permission !== 'default') return;
    Notification.requestPermission().catch(() => { });
}

function announceReplyIfHidden(replyText) {
    if (!document.hidden) return;
    unreadReply = true;
    updateFormState();
    if (typeof Notification !== 'undefined' && Notification.permission === 'granted') {
        const preview = replyText.replace(/\s+/g, ' ').slice(0, 140);
        const notification = new Notification('Closure replied', { body: preview, tag: 'rhodes-reply' });
        notification.onclick = () => { window.focus(); notification.close(); };
    }
}

document.addEventListener('visibilitychange', () => {
    if (!document.hidden && unreadReply) {
        unreadReply = false;
        updateFormState();
    }
});

// ---------- sending a message ----------

function addRetryButton(statusLine, retryTurn) {
    const retryButton = document.createElement('button');
    retryButton.className = 'turn-action retry-button';
    retryButton.textContent = '↻ RETRY';
    statusLine.after(retryButton);
    retryButton.type = 'button';
    retryButton.title = 'Send this message again';
    retryButton.addEventListener('click', retryTurn);
}

async function sendMessage(messageText, attachmentsToSend, options) {
    const regenerate = options && options.regenerate;
    const watch = Boolean(options && options.watch);
    closeOpenQuestionCards();
    const attachmentIds = attachmentsToSend.filter(attachment => attachment.id).map(attachment => attachment.id);
    const userMessage = createUserMessage(messagesElement, messageText, attachmentsToSend, watch ? options.sentAt : new Date().toISOString(), false);
    const closureMessage = createClosureMessage(messagesElement, false);
    const statusLine = addElement(closureMessage.bodyElement, 'div', 'status', watch ? 'catching up…' : regenerate ? 'regenerating…' : 'waiting…');
    let answer = null;
    let turnConversationId = currentConversationId;
    let answerFinished = false;
    let compactedDuringTurn = false;
    let turnFailed = false;
    const turnController = new AbortController();
    activeTurnController = turnController;
    activeTurnIsWatch = watch;
    activeTurnConversationId = currentConversationId;
    stopRequestedEarly = false;
    askForNotificationsOnce();
    resetTurnReadout();
    updateFormState();
    scrollToBottom();

    // Her reply can come in parts, one per step, with tool calls between them; this is the part being written now.
    function currentAnswer() {
        if (!answer) {
            answer = createAnswer(closureMessage.bodyElement, statusLine, '');
            closureMessage.openToolMarker = null;
        }
        return answer;
    }

    function finishAnswer() {
        if (activeTurnController === turnController) {
            activeTurnController = null;
            activeTurnIsWatch = false;
        }
        updateFormState();
        if (rerenderAfterTurn && turnConversationId === currentConversationId) {
            rerenderAfterTurn = false;
            loadConversation(currentConversationId);
        }
    }

    function handleEvent(chatEvent) {
        const wasNearBottom = isNearBottom();
        const isCurrentChat = turnConversationId === currentConversationId;
        switch (chatEvent.type) {
            case 'conversation':
                turnConversationId = chatEvent.text;
                if (activeTurnController === turnController) activeTurnConversationId = chatEvent.text;
                if (!currentConversationId) {
                    storeConversationId(chatEvent.text);
                    // The chat exists now and saved the picked mode with it; later picks go straight to the chat.
                    reviewPickedForNewChat = false;
                    autoApprovePickedForNewChat = false;
                    talkToPickedForNewChat = false;
                }
                if (stopRequestedEarly && activeTurnController === turnController) {
                    stopRequestedEarly = false;
                    requestStop(chatEvent.text);
                    turnController.abort();
                }
                break;
            case 'thinkingLevel':
                closureMessage.thinkingLevelText = chatEvent.text;
                closureMessage.metaLine.textContent = 'thinking ' + chatEvent.text;
                break;
            case 'speaker':
                showSpeaker(closureMessage, chatEvent.text);
                break;
            case 'memories':
                for (const memoryLine of parseMemoryList(chatEvent.text)) {
                    addMemoryChip(closureMessage, memoryLine);
                    addTurnMemory(memoryLine, false);
                }
                break;
            case 'journal':
                for (const entryText of JSON.parse(chatEvent.text)) addJournalChip(closureMessage, entryText);
                break;
            case 'jobs':
                // Closure B's finished jobs, handed to her with this message.
                for (const finishedJob of JSON.parse(chatEvent.text)) {
                    const chipElement = createElementBefore(closureMessage.workedDetails, 'span', 'memory-chip journal-chip');
                    addElement(chipElement, 'span', 'dot', '● ');
                    chipElement.appendChild(document.createTextNode('FROM CLOSURE B · #' + finishedJob.id + ' ' + finishedJob.title + ' · ' + finishedJob.status + (finishedJob.outcome ? ' · ' + finishedJob.outcome : '')));
                    if (typeof markJobNoticeSeen === 'function') markJobNoticeSeen(finishedJob.id);
                    document.querySelectorAll('.job-notice[data-job-id="' + finishedJob.id + '"]').forEach(noticeElement => noticeElement.remove());
                }
                break;
            case 'questions':
                addQuestionCard(closureMessage, JSON.parse(chatEvent.text), false);
                break;
            case 'approval': {
                const approval = JSON.parse(chatEvent.text);
                addApprovalCard(closureMessage, approval, statusLine);
                announceReplyIfHidden('Needs your OK: ' + approval.title);
                break;
            }
            case 'approval-timeout':
                markApprovalTimedOut(closureMessage, chatEvent.text);
                break;
            case 'attachments':
                if (userMessage.attachmentRow) userMessage.attachmentRow.remove();
                userMessage.messageElement.attachments = JSON.parse(chatEvent.text);
                userMessage.attachmentRow = addAttachmentChips(userMessage.bodyElement, userMessage.messageElement.attachments);
                break;
            case 'reasoning':
                closureMessage.thinkingText.textContent += chatEvent.text;
                updateWorkedSummary(closureMessage);
                statusLine.textContent = 'thinking… ' + closureMessage.thinkingText.textContent.length.toLocaleString() + ' chars';
                break;
            case 'content':
                currentAnswer().rawText += chatEvent.text;
                scheduleAnswerRender(answer);
                statusLine.textContent = 'writing…';
                break;
            case 'moveToReasoning':
                if (answer) {
                    closureMessage.thinkingText.textContent += answer.rawText;
                    answer.rawText = '';
                    renderAnswer(answer);
                    updateWorkedSummary(closureMessage);
                }
                break;
            case 'status':
                // Before the answer is done, a status is about the turn (a tool running).
                // After it, the only statuses left are compaction's.
                if (answerFinished) {
                    if (isCurrentChat) showCompaction(chatEvent.text);
                } else {
                    statusLine.hidden = false;
                    statusLine.textContent = chatEvent.text;
                }
                break;
            case 'tool':
                // What she wrote before this call stays in her reply: it's answer text like any other (some models answer
                // part of a question, use tools, then answer the rest). The part is finished; a collapsed tool line follows
                // it, and whatever she writes next starts a new part below. Only reasoning goes in the THOUGHT trail.
                // Little Handy's own steps ("handy · …") don't split the reply: his fact check runs after her answer is written.
                if (!String(chatEvent.toolName || '').startsWith('handy · ')) {
                    if (answer) {
                        if (answer.rawText.trim()) renderAnswer(answer);
                        else answer.element.remove();
                        answer = null;
                    }
                    addToolMarker(closureMessage, chatEvent.toolName, statusLine);
                }
                addToolStep(closureMessage, chatEvent.toolName, chatEvent.text, chatEvent.result);
                for (const sentFile of parseSentFiles(chatEvent.result)) {
                    closureMessage.openToolMarker = null;
                    addSentFileCard(closureMessage, sentFile, statusLine);
                }
                for (const artifact of parseArtifacts(chatEvent.result)) {
                    closureMessage.openToolMarker = null;
                    addArtifactCard(closureMessage, artifact, statusLine);
                    showNewArtifact(artifact);
                }
                addTurnTool(chatEvent.toolName);
                const memoryChange = parseMemoryChange(chatEvent.toolName, chatEvent.result);
                if (memoryChange) {
                    addMemoryChangeChip(closureMessage, memoryChange);
                    addTurnMemoryChange(memoryChange);
                }
                if (chatEvent.toolName === 'save_memory' && !String(chatEvent.result).startsWith('Error')) {
                    let savedContent = chatEvent.text;
                    try { savedContent = JSON.parse(chatEvent.text).content || savedContent; } catch { }
                    addTurnMemory(savedContent, true);
                }
                break;
            case 'done':
                answerFinished = true;
                closureMessage.metaLine.textContent = describeStatistics(chatEvent.statistics, closureMessage.thinkingLevelText);
                showSentTime(closureMessage.sentTimeElement, chatEvent.sentAt);
                statusLine.hidden = true;
                if (answer) renderAnswer(answer);
                addPinButton(userMessage.messageElement, turnConversationId, chatEvent.userMessageIndex, false);
                userMessage.messageElement.keptOnCore = true;
                userMessage.messageElement.coreIndex = chatEvent.userMessageIndex;
                if (answer && answer.rawText.trim()) addPinButton(closureMessage.messageElement, turnConversationId, chatEvent.replyMessageIndex, false);
                if (isCurrentChat) {
                    showContext(chatEvent.contextTokens, chatEvent.contextLimit, chatEvent.contextSplit);
                    showReplyStatistics(chatEvent.statistics);
                }
                announceReplyIfHidden(answer ? answer.rawText : '');
                refreshChatList();
                finishAnswer();
                break;
            case 'title':
                if (isCurrentChat) showTitle(chatEvent.text);
                refreshChatList();
                break;
            case 'compacted':
                compactedDuringTurn = true;
                if (isCurrentChat) {
                    showTitle(chatEvent.text);
                    showContext(chatEvent.contextTokens, chatEvent.contextLimit, chatEvent.contextSplit);
                }
                break;
            case 'error':
                turnFailed = true;
                statusLine.hidden = false;
                statusLine.className = 'status error';
                statusLine.textContent = chatEvent.text;
                break;
        }
        if (wasNearBottom) scrollToBottom();
        else updateJumpButton();
    }

    try {
        const response = watch ? await fetch('/chats/' + encodeURIComponent(options.conversationId) + '/turn/stream', { signal: turnController.signal }) : await fetch('/chat/stream', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                message: regenerate ? (options.editedText || '') : messageText,
                client: 'test page',
                thinking: thinkingSetting,
                review: currentConversationId || !reviewPickedForNewChat ? null : reviewSetting,
                autoApprove: currentConversationId || !autoApprovePickedForNewChat ? null : autoApproveSetting,
                talkTo: currentConversationId || !talkToPickedForNewChat ? null : talkToSetting,
                conversationId: currentConversationId,
                attachmentIds: regenerate ? [] : attachmentIds,
                regenerate: Boolean(regenerate),
                editIndex: regenerate && Number.isInteger(options.editIndex) ? options.editIndex : null,
            }),
            signal: turnController.signal,
        });
        const reader = response.body.getReader();
        const decoder = new TextDecoder();
        let bufferedText = '';

        while (true) {
            const { value, done } = await reader.read();
            if (done) break;
            bufferedText += decoder.decode(value, { stream: true });
            let separatorIndex;
            while ((separatorIndex = bufferedText.indexOf('\n\n')) >= 0) {
                const eventBlock = bufferedText.slice(0, separatorIndex);
                bufferedText = bufferedText.slice(separatorIndex + 2);
                if (eventBlock.startsWith('data: ')) handleEvent(JSON.parse(eventBlock.slice(6)));
            }
        }
        if (!turnFailed && !answerFinished) statusLine.hidden = true;
    } catch (requestError) {
        if (!answerFinished) {
            const wasStopped = requestError.name === 'AbortError';
            turnFailed = turnFailed || !wasStopped;
            statusLine.hidden = false;
            statusLine.className = wasStopped ? 'status stopped' : 'status error';
            statusLine.textContent = wasStopped ? 'stopped' : requestError.message;
        }
    } finally {
        if (!answerFinished) finishAnswer();
        if (turnConversationId === currentConversationId) hideCompaction();
    }

    // A regenerate that failed or was stopped gets its old turn put back by the core; show what the core really has.
    // After a stop, wait a moment so the core has finished putting it back before the chat is reloaded.
    // A watched turn that ended without an answer was stopped or failed; the core may have rolled it back, so show what it kept.
    if (watch && !answerFinished && !turnController.signal.aborted && turnConversationId === currentConversationId && !activeTurnController) {
        await new Promise(resolve => setTimeout(resolve, 500));
        await loadConversation(currentConversationId);
        return;
    }

    if (regenerate && (turnFailed || !answerFinished) && turnConversationId === currentConversationId) {
        if (!turnFailed) await new Promise(resolve => setTimeout(resolve, 1000));
        await loadConversation(currentConversationId);
        return;
    }

    // A new version finished: redraw from the core so the message gets its ◀ n/n ▶ arrows.
    if (regenerate && answerFinished && turnConversationId === currentConversationId && !activeTurnController) {
        await loadConversation(currentConversationId, { keepScroll: true });
        return;
    }

    // A message that failed (not one that was stopped) gets RETRY. The core didn't keep it, so it simply goes out again.
    if (turnFailed && !regenerate && !watch && turnConversationId === currentConversationId && !userMessage.messageElement.keptOnCore) {
        addRetryButton(statusLine, () => {
            if (activeTurnController || compactionInProgress || !modelReady) return;
            closureMessage.messageElement.remove();
            userMessage.messageElement.remove();
            sendMessage(messageText, attachmentsToSend, null);
        });
    }

    if (compactedDuringTurn && turnConversationId === currentConversationId) {
        // Another message may have started meanwhile; redraw once it's finished instead of under it.
        if (activeTurnController) rerenderAfterTurn = true;
        else await loadConversation(currentConversationId);
        refreshChatList();
    }
}

// ---------- drawers (narrow screens) ----------

function closeDrawers() {
    page.classList.remove('chats-open', 'readouts-open');
    drawerBackdrop.hidden = true;
}

function toggleDrawer(drawerClass) {
    const opening = !page.classList.contains(drawerClass);
    closeDrawers();
    if (opening) {
        page.classList.add(drawerClass);
        drawerBackdrop.hidden = false;
    }
}

// ---------- wiring ----------

messageForm.addEventListener('submit', submitEvent => {
    submitEvent.preventDefault();
    if (sendButton.disabled) return;
    const messageText = messageInput.value.trim();

    if (editingLastMessage) {
        if (!messageText) return;
        stopEditingLastMessage(true);
        regenerateLastTurn(messageText);
        return;
    }

    const readyAttachments = pendingAttachments.filter(attachment => attachment.status === 'ready');
    if (!messageText && readyAttachments.length === 0) return;
    messageInput.value = '';
    resizeMessageInput();
    clearDraft();
    pendingAttachments = [];
    renderPendingAttachments();
    sendMessage(messageText, readyAttachments, null);
});

messageInput.addEventListener('input', resizeMessageInput);
messageInput.addEventListener('input', saveDraft);

messageInput.addEventListener('keydown', keyEvent => {
    if (keyEvent.key === 'Enter' && !keyEvent.shiftKey) {
        keyEvent.preventDefault();
        messageForm.requestSubmit();
    } else if (keyEvent.key === 'ArrowUp' && messageInput.value === '' && !editingLastMessage) {
        keyEvent.preventDefault();
        startEditingLastMessage();
    }
});

// Pasted files become attachments; so does a very long pasted text, so it doesn't swamp the chat.
messageInput.addEventListener('paste', pasteEvent => {
    const clipboard = pasteEvent.clipboardData;
    if (!clipboard || editingLastMessage || compactionInProgress) return;
    if (clipboard.files.length > 0) {
        pasteEvent.preventDefault();
        uploadFiles([...clipboard.files]);
        return;
    }
    const pastedText = clipboard.getData('text/plain');
    if (pastedText.length >= pastedTextAttachmentCharacters) {
        pasteEvent.preventDefault();
        const pastedNumber = pendingAttachments.length + 1;
        uploadFiles([new File([pastedText], 'pasted text ' + pastedNumber + '.txt', { type: 'text/plain' })]);
    }
});

document.addEventListener('keydown', keyEvent => {
    if (isDialogOpen()) return;
    if (shortcutsOverlayBackdrop) {
        // The sheet takes Esc and ? while it's open, and swallows everything else so it never fights what's behind it.
        if (keyEvent.key === 'Escape' || keyEvent.key === '?') {
            keyEvent.preventDefault();
            closeShortcutsOverlay();
        }
        return;
    }
    if (keyEvent.key === 'Escape') {
        if (closeFileViewer()) return;
        if (activeTurnController) {
            // First Esc asks, so a stray key can't cut off a reply mid-sentence; the second one stops it for real.
            if (stopArmed) stopActiveTurn();
            else armStopConfirmation();
            return;
        }
        if (editingLastMessage) stopEditingLastMessage(true);
        else if (!closeSidePanel()) closeDrawers();
    }
    // "?" opens the shortcuts sheet, unless it was typed into an input box.
    const isTypingTarget = keyEvent.target instanceof HTMLElement && keyEvent.target.matches('input, textarea, select, [contenteditable]');
    if (keyEvent.key === '?' && !isTypingTarget) {
        keyEvent.preventDefault();
        openShortcutsOverlay();
    }
    if (keyEvent.ctrlKey && keyEvent.shiftKey && keyEvent.key.toLowerCase() === 'o') {
        keyEvent.preventDefault();
        startNewChat();
    }
});

function showReviewSetting(modeText) {
    reviewSetting = ['off', 'auto', 'on'].includes(modeText) ? modeText : reviewDefault;
    document.querySelectorAll('.review-option').forEach(optionButton => optionButton.setAttribute('aria-checked', String(optionButton.dataset.value === reviewSetting)));
}

// The dashboard default, for new chats and chats that never picked their own.
async function loadReviewDefault() {
    try {
        const response = await fetch('/review/default', { cache: 'no-store' });
        if (response.ok) reviewDefault = (await response.json()).mode || 'auto';
    } catch { }
    if (!currentConversationId) showReviewSetting(reviewDefault);
}

document.querySelectorAll('.review-option').forEach(optionButton => {
    optionButton.addEventListener('click', async () => {
        const previousSetting = reviewSetting;
        showReviewSetting(optionButton.dataset.value);
        if (!currentConversationId) {
            reviewPickedForNewChat = true;
            return;
        }
        try {
            const response = await fetch('/chats/' + currentConversationId + '/review', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ mode: reviewSetting }),
            });
            if (!response.ok) throw new Error(await readErrorText(response));
        } catch (error) {
            showReviewSetting(previousSetting);
            await showNotice('REVIEW', error.message);
        }
    });
});
loadReviewDefault();

function showAutoApproveSetting(enabled) {
    autoApproveSetting = enabled;
    document.querySelectorAll('.approve-option').forEach(optionButton => optionButton.setAttribute('aria-checked', String((optionButton.dataset.value === 'auto') === autoApproveSetting)));
}

document.querySelectorAll('.approve-option').forEach(optionButton => {
    optionButton.addEventListener('click', async () => {
        const previousSetting = autoApproveSetting;
        showAutoApproveSetting(optionButton.dataset.value === 'auto');
        if (!currentConversationId) {
            autoApprovePickedForNewChat = true;
            return;
        }
        try {
            const response = await fetch('/chats/' + currentConversationId + '/auto-approve', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ enabled: autoApproveSetting }),
            });
            if (!response.ok) throw new Error(await readErrorText(response));
        } catch (error) {
            showAutoApproveSetting(previousSetting);
            await showNotice('APPROVE', error.message);
        }
    });
});

function showTalkToSetting(value) {
    talkToSetting = value;
    document.querySelectorAll('.talk-option').forEach(optionButton => optionButton.setAttribute('aria-checked', String(optionButton.dataset.value === talkToSetting)));
}

document.querySelectorAll('.talk-option').forEach(optionButton => {
    optionButton.addEventListener('click', async () => {
        const previousSetting = talkToSetting;
        showTalkToSetting(optionButton.dataset.value);
        if (!currentConversationId) {
            talkToPickedForNewChat = true;
            return;
        }
        try {
            const response = await fetch('/chats/' + currentConversationId + '/talk-to', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ talkTo: talkToSetting }),
            });
            if (!response.ok) throw new Error(await readErrorText(response));
        } catch (error) {
            showTalkToSetting(previousSetting);
            await showNotice('TALK TO', error.message);
        }
    });
});

document.querySelectorAll('.think-option').forEach(optionButton => {
    optionButton.addEventListener('click', () => {
        thinkingSetting = optionButton.dataset.value;
        document.querySelectorAll('.think-option').forEach(otherButton => otherButton.setAttribute('aria-checked', String(otherButton === optionButton)));
    });
});

stopButton.addEventListener('click', stopActiveTurn);
stopConfirmButton.addEventListener('click', stopActiveTurn);
stopConfirmCancelButton.addEventListener('click', disarmStopConfirmation);
const shortcutHintsButton = document.getElementById('shortcutHintsButton');
if (shortcutHintsButton) shortcutHintsButton.addEventListener('click', openShortcutsOverlay);

document.getElementById('cancelEditButton').addEventListener('click', () => stopEditingLastMessage(true));
jumpButton.addEventListener('click', scrollToBottom);
window.addEventListener('scroll', updateJumpButton, { passive: true });
window.addEventListener('scroll', rememberScrollPosition, { passive: true });

attachButton.addEventListener('click', () => fileInput.click());
fileInput.addEventListener('change', () => {
    uploadFiles([...fileInput.files]);
    fileInput.value = '';
});

let dragDepth = 0;
conversationSection.addEventListener('dragenter', dragEvent => {
    if (!dragEvent.dataTransfer.types.includes('Files') || compactionInProgress) return;
    dragEvent.preventDefault();
    dragDepth++;
    conversationSection.classList.add('dragging');
});
conversationSection.addEventListener('dragover', dragEvent => {
    if (dragEvent.dataTransfer.types.includes('Files')) dragEvent.preventDefault();
});
conversationSection.addEventListener('dragleave', () => {
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0) conversationSection.classList.remove('dragging');
});
conversationSection.addEventListener('drop', dropEvent => {
    dropEvent.preventDefault();
    dragDepth = 0;
    conversationSection.classList.remove('dragging');
    if (!compactionInProgress && !editingLastMessage && dropEvent.dataTransfer.files.length > 0) uploadFiles([...dropEvent.dataTransfer.files]);
});

chatSearchInput.addEventListener('input', applyChatFilter);
document.getElementById('newChatButton').addEventListener('click', startNewChat);
document.getElementById('chatsToggle').addEventListener('click', () => toggleDrawer('chats-open'));
document.getElementById('readoutsToggle').addEventListener('click', () => toggleDrawer('readouts-open'));
document.getElementById('readoutsClose').addEventListener('click', closeDrawers);
drawerBackdrop.addEventListener('click', closeDrawers);

// A message typed into the home page's box arrives here and starts a new chat.
async function sendStartMessageFromHome(firstPoll) {
    const startMessage = readStorage(startMessageStorageKey);
    if (!startMessage) return;
    writeStorage(startMessageStorageKey, null);
    storeConversationId(null);
    await firstPoll;
    if (modelReady) {
        sendMessage(startMessage, [], null);
    } else {
        // The model is down: keep the message in the box instead of losing it.
        messageInput.value = startMessage;
        resizeMessageInput();
    }
}

updateFormState();
const firstModelPoll = startModelStatusPolling(modelStatus => showModelStatus(modelStatus.state, modelStatus.detail, modelStatus.tokensPerSecond));
refreshChatList();
if (readStorage(startMessageStorageKey)) sendStartMessageFromHome(firstModelPoll);
else {
    restoreDraft();
    if (currentConversationId) loadConversation(currentConversationId);
}