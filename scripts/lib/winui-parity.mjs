// Each row may cover several commands. A mention in an example or in
// another command's test description isn't evidence for that command.
export function parityRows(markdown) {
  const rows = new Map();
  const statuses = new Set(['PASS', 'MANUAL', 'OPEN', 'WAIVED']);
  const legend = new Set();
  let table;
  for (const raw of markdown.split(/\r?\n/u)) {
    const line = raw.trim();
    if (!line.startsWith('|')) {
      table = undefined;
      continue;
    }
    const cells = line.split(/(?<!\\)\|/u).slice(1, -1).map(value => value.trim());
    const [first] = cells;
    if (cells.length === 6 && first?.startsWith('`') && table !== 'features') {
      throw new Error(`Feature outside the coverage table: ${first}`);
    }
    if (!table) {
      table = first === 'ID' ? 'features' : first === 'Status' ? 'legend' : 'other';
      continue;
    }
    if (table === 'other' || /^:?-+:?$/u.test(first)) continue;
    const ids = [...first.matchAll(/`([^`]+)`/gu)].map(match => match[1]);
    if (table === 'legend') {
      if (cells.length === 2 && ids.length === 1 && cells[1]) legend.add(ids[0]);
      continue;
    }
    if (cells.length !== 6 || !ids.length) throw new Error(`Malformed feature row: ${first}`);
    const status = cells.at(-1).replace(/^`|`$/gu, '');
    if (!statuses.has(status)) throw new Error(`Unknown status for ${first}: ${status}`);
    if (status === 'OPEN') throw new Error(`Unresolved feature: ${first}`);
    for (const id of ids) {
      if (rows.has(id)) throw new Error(`Duplicate feature id: ${id}`);
      rows.set(id, status);
    }
  }
  for (const status of statuses) {
    if (!legend.has(status)) throw new Error(`Missing status definition: ${status}`);
  }
  if (!rows.size) throw new Error('Missing feature rows');
  return rows;
}
