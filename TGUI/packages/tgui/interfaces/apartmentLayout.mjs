export const copyLayout = (layout) => layout.map((item) => ({ ...item }));

export const footprint = (item, definition) => {
  const width = item.rotation % 2 ? definition.height : definition.width;
  const height = item.rotation % 2 ? definition.width : definition.height;
  const cells = [];
  for (let x = 0; x < width; x++) for (let y = 0; y < height; y++) cells.push([item.x + x, item.y + y]);
  return cells;
};

// A local hint only; the server validates the submitted plan independently.
export const validateLayout = (layout, room) => {
  const errors = {};
  const blocked = new Set();
  const counts = {};
  const ids = new Set();
  const floors = room.scene ? new Set(room.scene.tiles.map(cell => `${cell.x},${cell.y}`)) : null;
  const restricted = new Set((room.scene?.restricted || []).map(cell => `${cell.x},${cell.y}`));
  const staticBlocked = new Set((room.scene?.blocked || []).map(cell => `${cell.x},${cell.y}`));
  const mapped = room.catalog.filter(def => def.existingOnly);
  if (layout.length > Math.max(400, room.maxFurniture ?? 400)) errors.general = 'Не удалось разместить мебель: слишком много объектов.';
  for (const item of layout) {
    const def = room.catalog.find((entry) => entry.id === item.furniture);
    if (!def) { errors[item.id] = 'Предмет отсутствует в каталоге.'; continue; }
    if (def.existingOnly && item.id !== def.placementId || mapped.some(entry => entry.placementId === item.id && entry.id !== item.furniture)) errors[item.id] = 'Исходную обстановку нельзя копировать или заменять.';
    if (ids.has(item.id)) errors[item.id] = 'Повторяющийся предмет.';
    ids.add(item.id);
    if (![item.x, item.y, item.rotation].every(Number.isInteger) || item.rotation < 0 || item.rotation > 3) {
      errors[item.id] = 'Некорректное положение.'; continue;
    }
    if (def.canRotate === false && item.rotation !== (def.originalRotation || 0)) errors[item.id] = 'Этот предмет нельзя поворачивать.';
    const stockKey = def.product || item.furniture;
    counts[stockKey] = (counts[stockKey] || 0) + 1;
    if (counts[stockKey] > def.maxCount) errors[item.id] = 'Недостаточно доступных экземпляров.';
    for (const [x, y] of footprint(item, def)) {
      const key = `${x},${y}`;
      if (restricted.has(key)) errors[item.id] = "За пределами квартиры нельзя размещать предметы.";
      if ((room.reservedCells || []).some(cell => cell.x === x && cell.y === y)) errors[item.id] = 'Площадку лифта и коридор нельзя занимать мебелью.';
      if (floors ? !floors.has(key) : x < 1 || y < 1 || x >= room.width - 1 || y >= room.height - 1) errors[item.id] = 'Предмет пересекается со стеной.';
      if (def.layer === "Wall" && !(room.scene?.walls || []).some(cell => cell.x === x && cell.y === y)) errors[item.id] = "Настенный декор нужно разместить на стене.";
      if (x === room.arrivalX && (y === room.arrivalY || !room.scene && y === room.arrivalY + 1)) errors[item.id] = 'Площадка прибытия и терминал должны оставаться свободными.';
      // Object and floor-covering overlaps are the resident's choice.
      if (def.blocksMovement) blocked.add(key);
    }
  }
  const reach = (obstacles) => {
    const reachable = new Set([`${room.arrivalX},${room.arrivalY}`]);
    const queue = [[room.arrivalX, room.arrivalY]];
    for (let index = 0; index < queue.length; index++) {
      const [x, y] = queue[index];
      for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
        const nx = x + dx, ny = y + dy, key = `${nx},${ny}`;
        if (floors ? !floors.has(key) : nx < 1 || ny < 1 || nx >= room.width - 1 || ny >= room.height - 1) continue;
        if (obstacles.has(key) || staticBlocked.has(key) || restricted.has(key) || reachable.has(key)) continue;
        reachable.add(key); queue.push([nx, ny]);
      }
    }
    return reachable;
  };
  const reachable = reach(blocked);
  const baselineBlocked = new Set();
  for (const def of mapped.filter(def => def.blocksMovement))
    for (const [x, y] of footprint({ x: def.originalX, y: def.originalY, rotation: def.originalRotation }, def)) baselineBlocked.add(`${x},${y}`);
  for (const key of reach(baselineBlocked)) {
    if (!blocked.has(key) && !reachable.has(key)) errors.general = 'Мебель перекрывает проход к выходу.';
  }
  return errors;
};

// Keep the common WebView action limit unchanged; assemble large editor drafts locally.
export const sendApartmentLayout = (act, operation, layout) => {
  if (JSON.stringify({ layout }).length <= 6000) { act(operation, { layout }); return; }
  const chunks = [];
  let part = [];
  for (const item of layout) {
    if (part.length && JSON.stringify({ layout: [...part, item] }).length > 4000) { chunks.push(part); part = []; }
    part.push(item);
  }
  if (part.length) chunks.push(part);
  const upload = crypto.randomUUID();
  chunks.forEach((items, index) => act('layoutChunk', { upload, operation, index, count: chunks.length, layout: items }));
};
