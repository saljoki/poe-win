// C29 Personal & Project Memory Management UI module.
// Mounts into C24's persistent #surface-memory-mount container via registerMemoryFeature().
// Security invariants:
// - Pure DOM APIs (createElement / textContent / replaceChildren) only; zero HTML string parsing.
// - Explicit Personal vs Project scope tabs with synchronous list clearing, generation tokens,
//   per-refresh AbortController, and response scope filtering so stale personal fetches NEVER bleed into Project.
// - Preserves one idempotency key per unresolved ambiguous POST mutation across lost responses,
//   clears keys on definitive domain errors, and guards PUT/DELETE against concurrent double-submit.
// - Two-step explicit delete confirmation with X-Poe-Confirm-Delete: 1 and optimistic expectedVersion.

export const MEMORY_API_PREFIX = '/api/v1/collaboration/memory';

const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const AMBIGUOUS_ERROR_CODES = new Set(['invalidResponse', 'unavailable']);

export function isValidUuid(value) {
  return typeof value === 'string' && UUID_RE.test(value) && value !== '00000000-0000-0000-0000-000000000000';
}

export class MemoryApiError extends Error {
  constructor(code, detail = '') {
    super(detail || code || 'memoryError');
    this.code = code || 'unavailable';
    this.detail = detail || this.code;
  }
}

/**
 * Retains one idempotency key per unresolved ambiguous logical operation so retrying after a lost
 * response or network interruption reuses the exact same key instead of duplicating mutations,
 * while releasing keys on definitive domain/validation errors and preventing concurrent duplicate submits.
 */
export class MemoryMutationTracker {
  constructor(idGenerator = () => crypto.randomUUID()) {
    this.idGenerator = idGenerator;
    this.keys = new Map();
    this.inFlight = new Set();
  }

  getOrCreateKey(operationKey) {
    if (!this.keys.has(operationKey)) {
      this.keys.set(operationKey, this.idGenerator());
    }
    return this.keys.get(operationKey);
  }

  isBusy(operationKey) {
    return this.inFlight.has(operationKey);
  }

  async run(operationKey, fn) {
    if (this.inFlight.has(operationKey)) {
      throw new MemoryApiError('conflict', 'Operation already in progress.');
    }
    const idempotencyKey = this.getOrCreateKey(operationKey);
    this.inFlight.add(operationKey);
    try {
      const result = await fn(idempotencyKey);
      this.keys.delete(operationKey);
      return result;
    } catch (err) {
      // Clear key on definitive rejection (400/401/403/404/409); retain ONLY on ambiguous/network failure.
      if (err instanceof MemoryApiError && !AMBIGUOUS_ERROR_CODES.has(err.code)) {
        this.keys.delete(operationKey);
      }
      throw err;
    } finally {
      this.inFlight.delete(operationKey);
    }
  }

  async runExclusive(operationKey, fn) {
    if (this.inFlight.has(operationKey)) {
      throw new MemoryApiError('conflict', 'Operation already in progress.');
    }
    this.inFlight.add(operationKey);
    try {
      return await fn();
    } finally {
      this.inFlight.delete(operationKey);
    }
  }

  clearKey(operationKey) {
    this.keys.delete(operationKey);
  }
}

export async function memoryRequest(path, {
  method = 'GET',
  body = null,
  headers = {},
  apiPrefix = MEMORY_API_PREFIX,
  fetcher = fetch,
  signal = undefined
} = {}) {
  const reqHeaders = { Accept: 'application/json', ...headers };
  const init = {
    method,
    credentials: 'same-origin',
    cache: 'no-store',
    redirect: 'error',
    headers: reqHeaders,
    signal
  };

  if (method !== 'GET' && method !== 'HEAD') {
    reqHeaders['X-Poe-Operator'] = '1';
  }
  if (body !== null) {
    reqHeaders['Content-Type'] = 'application/json';
    init.body = JSON.stringify({ schemaVersion: 1, data: body });
  }

  const response = await fetcher(apiPrefix + path, init);
  let envelope;
  try {
    envelope = await response.json();
  } catch {
    throw new MemoryApiError('invalidResponse', 'Invalid JSON response from memory endpoint.');
  }

  if (!envelope || envelope.schemaVersion !== 1 || !('data' in envelope)) {
    throw new MemoryApiError('invalidResponse', 'Invalid envelope from memory endpoint.');
  }
  if (!response.ok) {
    throw new MemoryApiError(envelope.data?.code || 'unavailable', envelope.data?.detail || 'Memory request failed.');
  }
  return envelope.data;
}

function el(tag, text = '', className = '') {
  const node = document.createElement(tag);
  if (text) node.textContent = text;
  if (className) node.className = className;
  return node;
}

function formatUtcDayOffset(daysFromToday) {
  const d = new Date(Date.now() + daysFromToday * 86400000);
  return d.toISOString().slice(0, 10);
}

/**
 * Creates a C29 memory management component compatible with C24's registerMemoryFeature().
 */
export function createMemoryFeature({
  apiPrefix = MEMORY_API_PREFIX,
  fetcher = fetch,
  idGenerator = () => crypto.randomUUID()
} = {}) {
  let controller = null;

  return {
    mount(slotEl) {
      if (controller) controller.unmount();
      controller = createController(slotEl, { apiPrefix, fetcher, idGenerator });
      controller.start();
    },
    update(slotEl) {
      if (!controller || controller.slotEl !== slotEl) {
        if (controller) controller.unmount();
        controller = createController(slotEl, { apiPrefix, fetcher, idGenerator });
        controller.start();
        return;
      }
      controller.checkForChanges();
    },
    unmount(slotEl) {
      if (controller) {
        controller.unmount();
        controller = null;
      }
      if (slotEl) slotEl.replaceChildren();
    }
  };
}

function createController(slotEl, config) {
  const lifecycleAbort = new AbortController();
  let refreshAbort = null;
  let refreshGeneration = 0;
  const tracker = new MemoryMutationTracker(config.idGenerator);

  const state = {
    activeScope: 'personal',
    query: '',
    conflictsOnly: false,
    serverState: null,
    notes: [],
    selectedNoteId: null,
    selectedNote: null,
    selectedNoteVersion: null,
    pendingDeleteId: null,
    exportJson: '',
    statusMessage: '',
    errorMessage: '',
    loading: false,
    draftNoteId: config.idGenerator(),
    lastCreateAttemptSignature: null,
    draftTitle: '',
    draftTopicKey: '',
    draftKind: 'note',
    draftBody: '',
    draftClassification: 'private',
    draftValidUntil: formatUtcDayOffset(30),
    draftRetainUntil: formatUtcDayOffset(90),
    draftDisclosureMode: 'localOnly',
    draftExplicitApproval: false,
    editTitle: '',
    editBody: '',
    editTopicKey: '',
    editValidUntil: '',
    editRetainUntil: '',
    editDisclosureMode: 'localOnly',
    resolveReason: '',
    resolveBody: '',
    disclosureProviderId: '',
    disclosureMaxClass: 'private',
    disclosureExpires: formatUtcDayOffset(30)
  };

  let mounted = false;
  let checking = false;
  // What the list was last asked for. A search still being typed is not part of it.
  let shown = { query: '', conflictsOnly: false };

  const call = (path, opts = {}) => memoryRequest(path, {
    ...opts,
    apiPrefix: config.apiPrefix,
    fetcher: config.fetcher,
    signal: opts.signal ?? lifecycleAbort.signal
  });

  function draftSignature() {
    return JSON.stringify([
      state.draftKind,
      state.draftTitle.trim(),
      state.draftBody.trim(),
      state.draftTopicKey.trim() || null,
      state.draftClassification,
      state.draftValidUntil,
      state.draftRetainUntil,
      state.draftDisclosureMode
    ]);
  }

  function onDraftEdited() {
    if (state.lastCreateAttemptSignature !== null && draftSignature() !== state.lastCreateAttemptSignature) {
      tracker.clearKey(`create:${state.draftNoteId}`);
      state.draftNoteId = config.idGenerator();
      state.lastCreateAttemptSignature = null;
    }
  }

  // An error stays beside it: the change was made, but the refresh after it failed.
  function setStatus(msg) {
    state.statusMessage = msg;
    render();
  }

  function setError(err) {
    state.errorMessage = err instanceof Error ? err.message : String(err);
    state.statusMessage = '';
    render();
  }

  // Clears the last error. The answer is true when the host's state was read, so that it covers the change just made.
  async function refreshAll() {
    if (!mounted) return false;
    if (refreshAbort) refreshAbort.abort();
    refreshAbort = new AbortController();
    const signal = refreshAbort.signal;
    const gen = ++refreshGeneration;
    const requestedScope = state.activeScope;
    let read = false;

    state.errorMessage = '';
    state.loading = true;
    render();
    try {
      const serverState = await call('/state', { signal });
      if (!mounted || gen !== refreshGeneration || requestedScope !== state.activeScope) return false;
      state.serverState = serverState;
      read = true;
      await refreshNotesOnly(gen, requestedScope, signal);
    } catch (err) {
      if (!signal.aborted && !lifecycleAbort.signal.aborted && mounted && gen === refreshGeneration) {
        setError(err);
      }
    } finally {
      if (mounted && gen === refreshGeneration) {
        state.loading = false;
        render();
      }
    }
    return read;
  }

  function notesPath(scope, filter) {
    const params = new URLSearchParams({ scope });
    if (filter.query) params.set('q', filter.query);
    if (filter.conflictsOnly) params.set('conflictsOnly', 'true');
    return `/notes?${params.toString()}`;
  }

  const requestExport = () => call('/export', { method: 'POST', body: { scope: 'personal' } });
  // An export without the time it was made.
  const exportContent = exported => JSON.stringify({ ...exported, exportedUtc: null });

  // A note deleted or expired elsewhere must not stay on this page. A shown export is compared with a new one, because it
  // holds notes that the list may not. Nothing is redrawn while nothing has changed, and a failed check changes nothing:
  // the next one is seconds away.
  async function checkForChanges() {
    if (!mounted || checking || state.loading || slotEl.closest?.('[hidden]')) return;
    checking = true;
    const gen = refreshGeneration;
    const scope = state.activeScope;
    const exported = state.exportJson;
    try {
      const serverState = await call('/state');
      const rawNotes = await call(notesPath(scope, shown));
      const outdated = exported && exportContent(await requestExport()) !== exportContent(JSON.parse(exported));
      if (!mounted || gen !== refreshGeneration || scope !== state.activeScope) return;
      const notes = Array.isArray(rawNotes) ? rawNotes.filter(n => n && n.scope === scope) : [];
      if (!outdated && JSON.stringify([serverState, notes]) === JSON.stringify([state.serverState, state.notes])) return;
      state.serverState = serverState;
      if (outdated && state.exportJson === exported) state.exportJson = '';
      showNotes(notes, true);
      render();
    } catch {
      // The workspace itself reports a lost connection or a refused certificate.
    } finally {
      checking = false;
    }
  }

  async function refreshNotesOnly(gen, requestedScope, signal) {
    const filter = { query: state.query.trim(), conflictsOnly: state.conflictsOnly };
    const rawNotes = await call(notesPath(requestedScope, filter), { signal });
    if (!mounted || gen !== refreshGeneration || requestedScope !== state.activeScope) return;
    shown = filter;

    // Defense-in-depth: never render rows whose declared scope differs from the active tab.
    showNotes(Array.isArray(rawNotes) ? rawNotes.filter(n => n && n.scope === requestedScope) : [], false);
  }

  // The note is gone, but the host could not yet wipe its text from the file.
  const notErased = () => state.serverState?.forgottenTextErased === false;

  function editing() {
    const n = state.selectedNote;
    return Boolean(n) && (state.editTitle !== (n.title || '') || state.editBody !== (n.body || '') || state.editTopicKey !== (n.topicKey || '') ||
      state.editValidUntil !== n.validUntil || state.editRetainUntil !== n.retainUntil || state.editDisclosureMode !== n.disclosureMode);
  }

  function showNotes(notes, keepEdit) {
    state.notes = notes;
    if (state.selectedNoteId) {
      const found = state.notes.find(n => n.noteId === state.selectedNoteId);
      if (found && keepEdit && state.selectedNoteVersion !== found.version && editing()) {
        // Saving the operator's unsaved edit is then refused, because it was made on an older version.
      } else if (found) {
        const versionChanged = state.selectedNoteVersion !== found.version;
        state.selectedNote = found;
        if (versionChanged) {
          selectNote(found, false);
        }
      } else {
        state.selectedNoteId = null;
        state.selectedNote = null;
        state.selectedNoteVersion = null;
        state.pendingDeleteId = null;
      }
    }
  }

  function selectNote(note, shouldRender = true) {
    state.selectedNoteId = note.noteId;
    state.selectedNote = note;
    state.selectedNoteVersion = note.version;
    state.pendingDeleteId = null;
    state.editTitle = note.title || '';
    state.editBody = note.body || '';
    state.editTopicKey = note.topicKey || '';
    state.editValidUntil = note.validUntil || formatUtcDayOffset(30);
    state.editRetainUntil = note.retainUntil || formatUtcDayOffset(90);
    state.editDisclosureMode = note.disclosureMode || 'localOnly';
    state.resolveReason = '';
    state.resolveBody = note.body || '';
    if (shouldRender) render();
  }

  async function handleConsentToggle(granted) {
    if (!state.serverState) return;
    try {
      const opKey = `consent:${granted ? 'grant' : 'revoke'}`;
      await tracker.run(opKey, idempotencyKey =>
        call('/consent', { method: 'POST', body: { idempotencyKey, granted } })
      );
      if (!mounted) return;
      if (!granted) state.exportJson = '';
      await refreshAll();
      if (!mounted) return;
      setStatus(granted ? 'Personal memory consent granted.' : 'Personal memory consent revoked. Agent recall and provider disclosures disabled.');
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  async function handleCreateNote(ev) {
    ev.preventDefault();
    if (state.activeScope !== 'personal') {
      setError(new MemoryApiError('denied', 'Personal notes can only be created in the Personal scope.'));
      return;
    }
    if (!state.draftExplicitApproval) {
      setError(new MemoryApiError('invalidInput', 'Explicit operator approval is required before storing a personal note.'));
      return;
    }
    const sig = draftSignature();
    state.lastCreateAttemptSignature = sig;
    try {
      const opKey = `create:${state.draftNoteId}`;
      const created = await tracker.run(opKey, idempotencyKey =>
        call('/notes', {
          method: 'POST',
          body: {
            idempotencyKey,
            noteId: state.draftNoteId,
            scope: 'personal',
            kind: state.draftKind,
            title: state.draftTitle.trim(),
            body: state.draftBody.trim(),
            topicKey: state.draftTopicKey.trim() || null,
            classification: state.draftClassification,
            validUntil: state.draftValidUntil,
            retainUntil: state.draftRetainUntil,
            disclosureMode: state.draftDisclosureMode,
            allowedProviderIds: [],
            provenanceKind: 'operatorDirect',
            explicitOperatorApproval: true,
            sourceRoomId: null,
            sourceMessageId: null,
            externalAccountSource: null
          }
        })
      );
      if (!mounted) return;
      state.draftNoteId = config.idGenerator();
      state.lastCreateAttemptSignature = null;
      state.draftTitle = '';
      state.draftTopicKey = '';
      state.draftBody = '';
      state.draftExplicitApproval = false;
      selectNote(created, false);
      await refreshAll();
      if (!mounted) return;
      setStatus(`Stored personal note v${created.version}.`);
    } catch (err) {
      if (err instanceof MemoryApiError && !AMBIGUOUS_ERROR_CODES.has(err.code)) {
        state.draftNoteId = config.idGenerator();
        state.lastCreateAttemptSignature = null;
      }
      if (mounted) setError(err);
    }
  }

  async function handleUpdateNote(ev) {
    ev.preventDefault();
    const note = state.selectedNote;
    if (!note || note.scope !== 'personal') return;
    try {
      const updated = await tracker.runExclusive(`edit:${note.noteId}`, () =>
        call(`/notes/${note.noteId}`, {
          method: 'PUT',
          body: {
            expectedVersion: note.version,
            title: state.editTitle.trim(),
            body: state.editBody.trim(),
            topicKey: state.editTopicKey.trim() || null,
            classification: note.classification,
            validUntil: state.editValidUntil.trim() || note.validUntil,
            retainUntil: state.editRetainUntil.trim() || note.retainUntil,
            disclosureMode: state.editDisclosureMode,
            allowedProviderIds: state.editDisclosureMode === 'localOnly' ? [] : (note.allowedProviderIds || [])
          }
        })
      );
      if (!mounted) return;
      selectNote(updated, false);
      await refreshAll();
      if (!mounted) return;
      setStatus(`Updated personal note to v${updated.version}.`);
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  async function handleConfirmDelete(note) {
    if (!note || note.scope !== 'personal') return;
    try {
      await tracker.runExclusive(`delete:${note.noteId}`, () =>
        call(`/notes/${note.noteId}?expectedVersion=${note.version}`, {
          method: 'DELETE',
          headers: { 'X-Poe-Confirm-Delete': '1' }
        })
      );
      if (!mounted) return;
      state.selectedNoteId = null;
      state.selectedNote = null;
      state.selectedNoteVersion = null;
      state.pendingDeleteId = null;
      state.exportJson = '';
      const erased = await refreshAll() && state.serverState.forgottenTextErased === true;
      if (!mounted) return;
      setStatus(erased ? 'Personal note permanently deleted and tombstoned.' : 'Personal note deleted and tombstoned.');
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  async function handleResolveConflict(note) {
    if (!note || note.conflictState !== 'conflicting' || !Array.isArray(note.conflictingNoteIds) || !note.conflictingNoteIds.length) return;

    try {
      // Ensure EVERY conflicting sibling is accounted for, fetching any sibling hidden by active search filters.
      const supersededNotes = [];
      for (const cid of note.conflictingNoteIds) {
        let sibling = state.notes.find(n => n.noteId === cid);
        if (!sibling) {
          sibling = await call(`/notes/${cid}?scope=personal`);
        }
        if (!sibling || sibling.scope !== 'personal' || typeof sibling.version !== 'number') {
          throw new MemoryApiError('conflict', 'Unable to verify version of all conflicting sibling notes.');
        }
        supersededNotes.push({ noteId: sibling.noteId, expectedVersion: sibling.version });
      }
      if (supersededNotes.length !== note.conflictingNoteIds.length) {
        throw new MemoryApiError('conflict', 'All conflicting sibling notes must be verified before resolving.');
      }

      const opKey = `resolve:${note.noteId}:v${note.version}`;
      const resolved = await tracker.run(opKey, idempotencyKey =>
        call(`/notes/${note.noteId}/resolve-conflict`, {
          method: 'POST',
          body: {
            idempotencyKey,
            winningExpectedVersion: note.version,
            supersededNotes,
            reason: state.resolveReason.trim() || 'Operator resolved conflict',
            updatedWinningBody: state.resolveBody.trim() || null
          }
        })
      );
      if (!mounted) return;
      selectNote(resolved, false);
      await refreshAll();
      if (!mounted) return;
      setStatus(`Conflict resolved; winning note is now v${resolved.version}.`);
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  async function handleSetDisclosure(ev) {
    ev.preventDefault();
    const providerId = state.disclosureProviderId.trim();
    if (!isValidUuid(providerId)) {
      setError(new MemoryApiError('invalidInput', 'Enter a valid provider UUID.'));
      return;
    }
    try {
      const opKey = `disclosure:set:${providerId}`;
      await tracker.run(opKey, idempotencyKey =>
        call('/disclosures', {
          method: 'POST',
          body: {
            idempotencyKey,
            providerId,
            allowed: true,
            maxClassification: state.disclosureMaxClass,
            allowedKinds: ['note', 'decision', 'preference'],
            expiresUtcDay: state.disclosureExpires
          }
        })
      );
      if (!mounted) return;
      state.disclosureProviderId = '';
      await refreshAll();
      if (!mounted) return;
      setStatus('Provider disclosure policy updated.');
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  async function handleRevokeProvider(providerId) {
    try {
      const opKey = `disclosure:revoke:${providerId}`;
      await tracker.run(opKey, idempotencyKey =>
        call(`/disclosures/${providerId}/revoke`, {
          method: 'POST',
          body: { idempotencyKey }
        })
      );
      if (!mounted) return;
      await refreshAll();
      if (!mounted) return;
      setStatus(`Revoked personal memory disclosure for provider ${providerId}.`);
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  async function handleRevokeAll() {
    try {
      const opKey = 'disclosure:revoke-all';
      const res = await tracker.run(opKey, idempotencyKey =>
        call('/disclosures/revoke-all', {
          method: 'POST',
          body: { idempotencyKey }
        })
      );
      if (!mounted) return;
      await refreshAll();
      if (!mounted) return;
      setStatus(`Revoked disclosure for ${res.revokedCount} provider(s).`);
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  async function handleExport() {
    try {
      const exported = await requestExport();
      if (!mounted) return;
      state.exportJson = JSON.stringify(exported, null, 2);
      state.errorMessage = '';
      setStatus(`Exported ${exported.notes?.length ?? 0} personal note(s).`);
    } catch (err) {
      if (mounted) setError(err);
    }
  }

  function render() {
    if (!mounted) return;
    const root = el('div', '', 'c29-memory-root');
    root.dataset.memoryUi = 'c29';
    root.dataset.activeScope = state.activeScope;

    const header = el('section', '', 'surface-card');
    const headRow = el('div', '', 'card-head');
    headRow.append(
      el('h2', 'Memory management'),
      el('span', state.activeScope === 'personal' ? 'Personal scope (local isolated)' : 'Project scope (C14)', 'pill')
    );
    header.append(headRow);
    header.append(el('p', 'Personal memory is strictly isolated from work projects. No automatic personal-to-project sharing and no connected-account ingestion.', 'placeholder'));

    const scopeTabs = el('div', '', 'actions');
    scopeTabs.setAttribute('role', 'tablist');
    scopeTabs.setAttribute('aria-label', 'Knowledge scope');
    for (const [scopeId, label] of [['personal', 'Personal knowledge'], ['project', 'Project knowledge (C14)']]) {
      // A host without project memory does not list that scope, so its tab is not offered.
      if (scopeId === 'project' && !state.serverState?.scopes?.includes('project')) continue;
      const btn = el('button', label, state.activeScope === scopeId ? 'primary' : '');
      btn.type = 'button';
      btn.setAttribute('role', 'tab');
      btn.setAttribute('aria-selected', String(state.activeScope === scopeId));
      btn.dataset.scopeTab = scopeId;
      btn.addEventListener('click', () => {
        if (state.activeScope === scopeId) return;
        // Synchronously clear previous scope's notes & export output before fetching new scope!
        state.activeScope = scopeId;
        state.notes = [];
        state.selectedNoteId = null;
        state.selectedNote = null;
        state.selectedNoteVersion = null;
        state.pendingDeleteId = null;
        state.exportJson = '';
        refreshAll();
      });
      scopeTabs.append(btn);
    }
    header.append(scopeTabs);

    const consent = state.serverState?.consent;
    const consentRow = el('div', '', 'actions');
    const consentLabel = el('span', !state.serverState
      ? 'Personal consent: Loading...'
      : consent?.granted
        ? `Personal consent: Granted (rev ${consent.revision})`
        : 'Personal consent: Revoked (personal writes & agent recall blocked)');
    consentLabel.dataset.consentStatus = !state.serverState ? 'loading' : consent?.granted ? 'granted' : 'revoked';
    const consentBtn = el('button', consent?.granted ? 'Revoke consent' : 'Grant personal consent');
    consentBtn.type = 'button';
    consentBtn.disabled = !state.serverState;
    consentBtn.dataset.action = consent?.granted ? 'revoke-consent' : 'grant-consent';
    consentBtn.addEventListener('click', () => handleConsentToggle(!consent?.granted));
    consentRow.append(consentLabel, consentBtn);
    header.append(consentRow);

    if (notErased()) {
      const notice = el('p', 'Text of a deleted, expired or changed note is not yet erased from the notes file. The host tries every hour and when it starts. If this stays longer, another program may be using that file.', 'memory-error');
      notice.setAttribute('role', 'status');
      notice.dataset.memoryStatus = 'notErased';
      header.append(notice);
    }
    if (state.statusMessage) {
      const banner = el('p', state.statusMessage, 'memory-status');
      banner.setAttribute('role', 'status');
      banner.dataset.memoryStatus = 'ok';
      header.append(banner);
    }
    if (state.errorMessage) {
      const errBanner = el('p', state.errorMessage, 'memory-error');
      errBanner.setAttribute('role', 'alert');
      errBanner.dataset.memoryStatus = 'error';
      header.append(errBanner);
    }

    root.append(header);

    const searchCard = el('section', '', 'surface-card');
    const searchForm = el('form', '');
    searchForm.dataset.memorySearchForm = '1';
    const searchInput = el('input');
    searchInput.type = 'search';
    searchInput.name = 'q';
    searchInput.value = state.query;
    searchInput.placeholder = `Search ${state.activeScope} notes...`;
    searchInput.setAttribute('aria-label', 'Search memory notes');
    searchInput.addEventListener('input', () => { state.query = searchInput.value; });

    const conflictLabel = el('label', '');
    const conflictCheck = el('input');
    conflictCheck.type = 'checkbox';
    conflictCheck.checked = state.conflictsOnly;
    conflictCheck.dataset.filterConflicts = '1';
    conflictCheck.addEventListener('change', () => {
      state.conflictsOnly = conflictCheck.checked;
      refreshAll();
    });
    conflictLabel.append(conflictCheck, document.createTextNode(' Conflicting notes only'));

    const searchBtn = el('button', 'Search', 'primary');
    searchBtn.type = 'submit';
    searchForm.addEventListener('submit', ev => {
      ev.preventDefault();
      refreshAll();
    });
    searchForm.append(searchInput, conflictLabel, searchBtn);
    searchCard.append(searchForm);

    const list = el('ul', '', 'plain-list');
    list.dataset.memoryNotesList = '1';
    if (!state.notes.length) {
      list.append(el('li', state.loading ? `Loading ${state.activeScope} notes...` : `No ${state.activeScope} notes found.`));
    } else {
      for (const note of state.notes) {
        const li = el('li', '', 'memory-note-row');
        li.dataset.noteId = note.noteId;
        li.dataset.noteScope = note.scope;
        li.dataset.conflictState = note.conflictState;
        const btn = el('button', '', note.noteId === state.selectedNoteId ? 'primary' : '');
        btn.type = 'button';
        btn.dataset.selectNote = note.noteId;
        const badge = note.conflictState === 'conflicting'
          ? ` [CONFLICT: ${note.conflictingNoteIds?.length ?? 0}]`
          : note.conflictState === 'superseded' ? ' [SUPERSEDED]' : '';
        btn.textContent = `${note.title} (${note.kind} · v${note.version} · ${note.disclosureMode})${badge}`;
        btn.addEventListener('click', () => selectNote(note));
        li.append(btn);
        list.append(li);
      }
    }
    searchCard.append(list);
    root.append(searchCard);

    if (state.selectedNote) {
      const n = state.selectedNote;
      const insp = el('section', '', 'surface-card');
      insp.dataset.memoryInspector = n.noteId;
      insp.append(el('h3', `Inspect: ${n.title}`));

      const dl = el('dl', '', 'compact-dl');
      const meta = [
        ['Scope', n.scope],
        ['Version', String(n.version)],
        ['Kind', n.kind],
        ['Topic', n.topicKey || 'None'],
        ['Classification', n.classification],
        ['Provenance', n.provenance?.kind || 'unknown'],
        ['Valid until', n.validUntil],
        ['Retain until', n.retainUntil],
        ['Disclosure', n.disclosureMode],
        ['Conflict state', n.conflictState]
      ];
      for (const [k, v] of meta) dl.append(el('dt', k), el('dd', v));
      insp.append(dl);

      const bodyPre = el('pre', n.body);
      bodyPre.dataset.noteBody = '1';
      insp.append(bodyPre);

      const superseded = n.conflictState === 'superseded';
      if (superseded) {
        insp.append(el('p', 'Another note on this topic was kept instead. This one can no longer be edited, but it stays stored until its retention day or until you delete it.', 'placeholder'));
      }
      if (n.scope === 'personal') {
        const editForm = el('form', '');
        editForm.dataset.editNoteForm = '1';
        const tIn = el('input');
        tIn.value = state.editTitle;
        tIn.dataset.editField = 'title';
        tIn.setAttribute('aria-label', 'Edit note title');
        tIn.addEventListener('input', () => { state.editTitle = tIn.value; });

        const topIn = el('input');
        topIn.value = state.editTopicKey;
        topIn.placeholder = 'Topic key (optional)';
        topIn.dataset.editField = 'topicKey';
        topIn.setAttribute('aria-label', 'Edit note topic key');
        topIn.addEventListener('input', () => { state.editTopicKey = topIn.value; });

        const bIn = el('textarea');
        bIn.value = state.editBody;
        bIn.dataset.editField = 'body';
        bIn.setAttribute('aria-label', 'Edit note body');
        bIn.addEventListener('input', () => { state.editBody = bIn.value; });

        const vIn = el('input');
        vIn.value = state.editValidUntil;
        vIn.dataset.editField = 'validUntil';
        vIn.setAttribute('aria-label', 'Valid until (YYYY-MM-DD)');
        vIn.addEventListener('input', () => { state.editValidUntil = vIn.value; });

        const rIn = el('input');
        rIn.value = state.editRetainUntil;
        rIn.dataset.editField = 'retainUntil';
        rIn.setAttribute('aria-label', 'Retain until (YYYY-MM-DD)');
        rIn.addEventListener('input', () => { state.editRetainUntil = rIn.value; });

        const dSel = el('select');
        dSel.dataset.editField = 'disclosureMode';
        dSel.setAttribute('aria-label', 'Note disclosure mode');
        dSel.append(new Option('Local only', 'localOnly'), new Option('Approved providers only', 'approvedProvidersOnly'));
        dSel.value = state.editDisclosureMode;
        dSel.addEventListener('change', () => { state.editDisclosureMode = dSel.value; });

        const saveBtn = el('button', `Save edit (v${n.version})`, 'primary');
        saveBtn.type = 'submit';
        editForm.addEventListener('submit', handleUpdateNote);
        editForm.append(tIn, topIn, bIn, vIn, rIn, dSel, saveBtn);
        if (!superseded) insp.append(editForm);

        const delBox = el('div', '', 'actions');
        if (state.pendingDeleteId !== n.noteId) {
          const delStart = el('button', 'Delete note');
          delStart.type = 'button';
          delStart.dataset.action = 'request-delete';
          delStart.addEventListener('click', () => {
            state.pendingDeleteId = n.noteId;
            render();
          });
          delBox.append(delStart);
        } else {
          const delConfirm = el('button', 'Confirm permanent delete', 'primary');
          delConfirm.type = 'button';
          delConfirm.dataset.action = 'confirm-delete';
          delConfirm.addEventListener('click', () => handleConfirmDelete(n));
          const delCancel = el('button', 'Cancel delete');
          delCancel.type = 'button';
          delCancel.addEventListener('click', () => {
            state.pendingDeleteId = null;
            render();
          });
          delBox.append(delConfirm, delCancel);
        }
        insp.append(delBox);

        if (n.conflictState === 'conflicting') {
          const resBox = el('div', '', 'conflict-resolution');
          resBox.dataset.conflictPanel = '1';
          resBox.append(el('h4', `Resolve conflict (${n.conflictingNoteIds.length} competing note(s) on topic "${n.topicKey}")`));
          const resIn = el('input');
          resIn.placeholder = 'Resolution reason (required)';
          resIn.value = state.resolveReason;
          resIn.setAttribute('aria-label', 'Conflict resolution reason');
          resIn.addEventListener('input', () => { state.resolveReason = resIn.value; });

          const resolveBtn = el('button', 'Keep this note & supersede conflicting notes', 'primary');
          resolveBtn.type = 'button';
          resolveBtn.dataset.action = 'resolve-conflict';
          resolveBtn.addEventListener('click', () => handleResolveConflict(n));
          resBox.append(resIn, resolveBtn);
          insp.append(resBox);
        }
      }
      root.append(insp);
    }

    if (state.activeScope === 'personal') {
      const createCard = el('section', '', 'surface-card');
      createCard.append(el('h3', 'Add approved personal note or decision'));
      const form = el('form', '');
      form.dataset.createNoteForm = '1';

      const titleIn = el('input');
      titleIn.placeholder = 'Title';
      titleIn.value = state.draftTitle;
      titleIn.setAttribute('aria-label', 'New note title');
      titleIn.addEventListener('input', () => { state.draftTitle = titleIn.value; onDraftEdited(); });

      const topicIn = el('input');
      topicIn.placeholder = 'Topic key (optional, e.g. pref.editor)';
      topicIn.value = state.draftTopicKey;
      topicIn.setAttribute('aria-label', 'New note topic key');
      topicIn.addEventListener('input', () => { state.draftTopicKey = topicIn.value; onDraftEdited(); });

      const kindSel = el('select');
      kindSel.setAttribute('aria-label', 'New note kind');
      kindSel.append(new Option('Note', 'note'), new Option('Decision', 'decision'), new Option('Preference', 'preference'));
      kindSel.value = state.draftKind;
      kindSel.addEventListener('change', () => { state.draftKind = kindSel.value; onDraftEdited(); });

      const discSel = el('select');
      discSel.setAttribute('aria-label', 'New note disclosure');
      discSel.append(new Option('Local only (default)', 'localOnly'), new Option('Approved providers only', 'approvedProvidersOnly'));
      discSel.value = state.draftDisclosureMode;
      discSel.addEventListener('change', () => { state.draftDisclosureMode = discSel.value; onDraftEdited(); });

      const bodyIn = el('textarea');
      bodyIn.placeholder = 'Approved personal note body (no credentials)';
      bodyIn.value = state.draftBody;
      bodyIn.setAttribute('aria-label', 'New note body');
      bodyIn.addEventListener('input', () => { state.draftBody = bodyIn.value; onDraftEdited(); });

      const approveLbl = el('label', '');
      const approveChk = el('input');
      approveChk.type = 'checkbox';
      approveChk.checked = state.draftExplicitApproval;
      approveChk.dataset.explicitApproval = '1';
      approveChk.addEventListener('change', () => { state.draftExplicitApproval = approveChk.checked; });
      approveLbl.append(approveChk, document.createTextNode(' I explicitly approve storing this personal note locally'));

      const createBtn = el('button', 'Create personal note', 'primary');
      createBtn.type = 'submit';
      form.addEventListener('submit', handleCreateNote);
      form.append(titleIn, topicIn, kindSel, discSel, bodyIn, approveLbl, createBtn);
      createCard.append(form);
      root.append(createCard);

      const discCard = el('section', '', 'surface-card');
      discCard.dataset.disclosurePanel = '1';
      discCard.append(el('h3', 'Provider-specific disclosure settings'));
      const dForm = el('form', '');
      dForm.dataset.disclosureForm = '1';
      const provIn = el('input');
      provIn.placeholder = 'Provider UUID';
      provIn.value = state.disclosureProviderId;
      provIn.setAttribute('aria-label', 'Provider UUID');
      provIn.addEventListener('input', () => { state.disclosureProviderId = provIn.value; });

      const allowBtn = el('button', 'Allow provider', 'primary');
      allowBtn.type = 'submit';
      const revokeAllBtn = el('button', 'Revoke all providers');
      revokeAllBtn.type = 'button';
      revokeAllBtn.dataset.action = 'revoke-all-providers';
      revokeAllBtn.addEventListener('click', handleRevokeAll);
      dForm.addEventListener('submit', handleSetDisclosure);
      dForm.append(provIn, allowBtn, revokeAllBtn);
      discCard.append(dForm);

      const dList = el('ul', '', 'plain-list');
      dList.dataset.disclosureList = '1';
      const disclosures = Array.isArray(state.serverState?.disclosures) ? state.serverState.disclosures : [];
      if (!disclosures.length) {
        dList.append(el('li', 'No providers allowed (default deny).'));
      } else {
        for (const d of disclosures) {
          const li = el('li', '');
          li.dataset.providerId = d.providerId;
          li.append(el('span', `${d.providerId} · ${d.allowed ? 'Allowed' : 'Revoked'} · max ${d.maxClassification} · rev ${d.revision}`));
          if (d.allowed) {
            const revBtn = el('button', 'Revoke');
            revBtn.type = 'button';
            revBtn.dataset.revokeProvider = d.providerId;
            revBtn.addEventListener('click', () => handleRevokeProvider(d.providerId));
            li.append(revBtn);
          }
          dList.append(li);
        }
      }
      discCard.append(dList);
      root.append(discCard);

      const exportCard = el('section', '', 'surface-card');
      exportCard.append(el('h3', 'Export personal memory'));
      const expBtn = el('button', 'Export personal memory JSON');
      expBtn.type = 'button';
      expBtn.dataset.action = 'export-personal';
      expBtn.addEventListener('click', handleExport);
      exportCard.append(expBtn);
      if (state.exportJson) {
        const expPre = el('pre', state.exportJson);
        expPre.dataset.exportOutput = '1';
        exportCard.append(expPre);
      }
      root.append(exportCard);
    }

    slotEl.replaceChildren(root);
  }

  return {
    slotEl,
    start() {
      mounted = true;
      render();
      refreshAll();
    },
    // The workspace calls this after each of its own refreshes, and when the operator opens the surface.
    checkForChanges,
    unmount() {
      mounted = false;
      refreshGeneration++;
      if (refreshAbort) refreshAbort.abort();
      lifecycleAbort.abort();
      slotEl.replaceChildren();
    }
  };
}
