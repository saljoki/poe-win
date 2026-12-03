export const prefix = '/api/v1/collaboration';
const errors = {
  invalidInput: 'Check the fields and try again.', unsupportedVersion: 'This client needs a compatible server.',
  tooLarge: 'The request exceeds the room limit.', unauthorized: 'Operator authorization is required.',
  denied: 'Room policy refused this request.', notFound: 'This room is unavailable.',
  staleVersion: 'The room changed. Review the refreshed room before trying again.',
  invalidState: 'This action is unavailable in the current room state.', hostBusy: 'Another room is using the host. Pause it before starting this room.',
  conflict: 'This request conflicts with an earlier action.', unavailable: 'The room service is unavailable.'
};
export class ApiError extends Error {
  constructor(code, textEntry = false) {
    super(code === 'denied' && textEntry
      ? 'Room policy refused this request. If the text contains a key or token, remove it and try again.'
      : errors[code] || 'The server returned an unexpected response.');
    this.code = code;
  }
}
export async function request(path, body, fetcher = fetch) {
  const options = { credentials: 'same-origin', cache: 'no-store', redirect: 'error', headers: { Accept: 'application/json' } };
  if (body !== undefined) {
    options.method = 'POST';
    options.headers['Content-Type'] = 'application/json';
    options.headers['X-Poe-Operator'] = '1';
    options.body = JSON.stringify({ schemaVersion: 1, data: body });
  }
  const response = await fetcher(prefix + path, options);
  let envelope;
  try { envelope = await response.json(); } catch { throw new ApiError('invalidResponse'); }
  if (envelope?.schemaVersion !== 1 || !envelope.data) throw new ApiError('invalidResponse');
  if (!response.ok) throw new ApiError(envelope.data.code, body !== undefined && (path === '/rooms' || path.endsWith('/messages')));
  return envelope.data;
}
export const validId = value => typeof value === 'string' && value!=='00000000-0000-0000-0000-000000000000' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
export function roomPath(id) {
  if (!validId(id)) throw new ApiError('invalidInput');
  return '/rooms/' + id;
}
// The cursor counts scanned events. A private event may advance it without a visible row.
export class Feed {
  constructor() { this.after = 0; }
  async read(path, roomId, onRow, read = request) {
    const page = await read(path + '?after=' + this.after + '&limit=50');
    if (!Array.isArray(page.items) || page.items.length > 50 || !Number.isSafeInteger(page.nextCursor) || page.nextCursor < this.after)
      throw new ApiError('invalidResponse');
    let previous = this.after;
    for (const row of page.items) {
      if (row.roomId !== roomId || !Number.isSafeInteger(row.sequence) || row.sequence <= previous || row.sequence > page.nextCursor)
        throw new ApiError('invalidResponse');
      previous = row.sequence;
    }
    for (const row of page.items) onRow(row);
    this.after = page.nextCursor;
  }
}

export async function inventory(path, key, pages, read = request) {
  const items = [];
  let after = null, more = false;
  for (let i=0; i<pages; i++) {
    const query = '?limit=50'+(after ? '&afterId='+after : '');
    const page = await read(path+query);
    if (!Array.isArray(page.items) || page.items.length>50) throw new ApiError('invalidResponse');
    for (const item of page.items) {
      const id = item[key];
      if (!validId(id) || (after && id.toLowerCase()<=after)) throw new ApiError('invalidResponse');
      after=id.toLowerCase(); items.push(item);
    }
    more=page.items.length===50;
    if (!more) break;
  }
  return {items,more};
}


export function reasonLabel(reason) {
  if (reason === 'hostStopped') return 'Host stopped during the turn';
  if (reason === 'turnUnknown') return 'Provider reported an unknown turn outcome';
  return reason;
}
