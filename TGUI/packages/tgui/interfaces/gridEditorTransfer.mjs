// Native scene state may exceed the 8192-character CEF action limit even for one item.
export function gridEditorTransfer(items) {
  const text = JSON.stringify(items);
  if (text.length > 32 * 1024 * 1024) throw Error('Сцена превышает 32 МиБ. Перенесите её несколькими выделениями.');
  const encoding = items.some(item => item.entityData) || items.some((_, index) => index % 16 === 0 && JSON.stringify(items.slice(index, index + 16)).length > 7000) ? 'json' : '';
  const chunks = [];
  if (encoding) {
    for (let offset = 0; offset < text.length;) {
      let end = Math.min(offset + 1024, text.length);
      if (end < text.length && text.charCodeAt(end - 1) >= 0xD800 && text.charCodeAt(end - 1) <= 0xDBFF) end--;
      chunks.push(text.slice(offset, end)); offset = end;
    }
  } else for (let offset = 0; offset < items.length; offset += 16) chunks.push(items.slice(offset, offset + 16));
  if (!chunks.length) chunks.push([]);
  return { encoding, chunks };
}
const clipboardHeader = /^DeepLagoon GridEditor 1\r?\n/;
const byte = value => value === undefined || Number.isInteger(value) && value >= 0 && value <= 255;

export function readGridClipboard(text) {
  const header = text?.match(clipboardHeader);
  if (!header) return null;
  if (text.length > 32 * 1024 * 1024) throw Error('Фрагмент превышает 32 МиБ.');
  let items;
  try { items = JSON.parse(text.slice(header[0].length)); }
  catch { throw Error('Буфер обмена содержит повреждённый фрагмент грида.'); }
  const ids = new Set();
  if (!Array.isArray(items) || !items.length || items.some(item => {
    if (!item || !['tile', 'entity', 'decal'].includes(item.kind) ||
        typeof item.id !== 'string' || !item.id || item.id.length > 80 || ids.has(item.id) ||
        typeof item.prototype !== 'string' || !item.prototype || item.prototype.length > 200 ||
        ![item.x, item.y, item.rotation].every(Number.isFinite) ||
        Math.abs(item.x) > 2147483647 || Math.abs(item.y) > 2147483647 ||
        (item.color !== undefined && (typeof item.color !== 'string' || !/^#[\da-f]{6}([\da-f]{2})?$/i.test(item.color))) ||
        (item.z !== undefined && !Number.isSafeInteger(item.z)) ||
        (item.pipeLayer !== undefined && !Number.isSafeInteger(item.pipeLayer)) ||
        (item.gasPorts !== undefined && !Number.isSafeInteger(item.gasPorts)) ||
        (item.anchored !== undefined && typeof item.anchored !== 'boolean') ||
        (item.cleanable !== undefined && typeof item.cleanable !== 'boolean') ||
        !byte(item.variant) || !byte(item.flags) || !byte(item.mirror) ||
        (item.entityData !== undefined && (typeof item.entityData !== 'string' || item.entityData.length > 2 * 1024 * 1024)) ||
        (item.entityGroup !== undefined && typeof item.entityGroup !== 'string')) return true;
    ids.add(item.id);
    return false;
  })) throw Error('Буфер обмена содержит повреждённый фрагмент грида.');
  return items;
}
