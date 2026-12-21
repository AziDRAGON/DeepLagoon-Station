import { useInterfaceStyleGuard } from './useInterfaceStyleGuard';
import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { GridEditorVisuals } from './gridEditorVisuals.mjs';
import { GridEditorScenePool } from './gridEditorScenePool.mjs';
import { updateItemIndex } from './gridEditorModel.mjs';
import { gridEditorTabEntries } from './gridEditorTabs.mjs';
import { gridEditorTransfer, readGridClipboard } from './gridEditorTransfer.mjs';
import { useBackend } from '../backend';
import { ColorSquare } from '../components/PlayerColorPicker';
import { visibleItem, editableItem, scopeDecalChanges, decalTemplate, collaborativeDraft, discardSuperseded, cellsBetween, trackLocalEdits, rebaseExpansion, resizeExpansion, copyItems, sameDraft, inside, stamp, draftIssues, makeTemplate, templateOrigin, matchingItems, projectTemplate, insertTemplate, makePatch, itemsAtPoint, editorKey, indexItems, nearbyItems, ensureWallFloors, cellOf, cellRectangle, eraseRectangle, moveSelection, drawOrder, replaceConflicts, mirrorChanges, reflectSelection } from './gridEditorModel.mjs';
import './GridEditor.scss';
import { EditorMenus, GridIcon, LayerVisibility, useEditorScale } from './GridEditorChrome';
import { useGridEditorReference } from './GridEditorReference';
import { GridEditorDecalSprite } from './GridEditorDecalSprite';
import { spriteLayers, spriteUrls } from './gridEditorSprites.mjs';
import { GridEditorScene, GridEditorSelection } from './GridEditorScene';
import { GridEditorSelect } from './GridEditorSelect';
import { GridEditorAtmos } from './GridEditorAtmos';
import { GridEditorIssues } from './GridEditorIssues';
import { GridEditorPeers, useGridEditorPeers } from './GridEditorPeers';
import { useGridEditorRoutes, GridEditorNetworks, GridEditorRouteHandles } from './GridEditorRoutes';
import { exportGridDraft, draftFileChunks } from './gridEditorExport.mjs';

const categories = [['tile', 'Полы'], ['wall', 'Стены'], ['entity', 'Объекты'], ['decal', 'Декали'], ['all', 'Все'], ['favorites', '★ Избранное'], ['templates', 'Шаблоны']];
const tools = [['pan', 'Перемещение · 1'], ['brush', 'Кисть · 2'], ['line', 'Линия · 3'], ['pick', 'Пипетка · E'], ['route', 'Трасса · 4']];
const panelNames = { properties: 'Свойства', layers: 'Слои', issues: 'Ошибки',
  grid: 'Грид', files: 'Файлы', mirror: 'Зеркало', reference: 'Подложка', networks: 'Сети', atmos: 'Атмосфера' };
const pageSize = 10;
const changesPlural = new Intl.PluralRules('ru');
const changesLabel = count => ({ one: 'изменение', few: 'изменения' }[changesPlural.select(count)] || 'изменений');
const visibilityLayers = [
  ['tile', 'Полы'], ['entity', 'Объекты и стены'], ['decal', 'Декали'],
  ['wire', 'Провода'], ['gas', 'Газовые трубы'], ['disposal', 'Трубы мусоросброса'], ['spawn', 'Спавн-маркеры'],
];
const Sprite = ({ images = [], color, cellSize = 32, native = false }) => <>{images.map((image, index) => color ?
  <GridEditorDecalSprite key={index} image={image} color={color} cellSize={cellSize} native={native} /> :
  <img key={index} src={image.url} alt="" draggable={false} style={native && image.native ? {
    left:'50%',top:'50%',width:image.width*cellSize/32,height:image.height*cellSize/32,maxWidth:'none',maxHeight:'none',transformOrigin:'0 0',
    transform:`matrix(${image.m11},${-image.m12},${-image.m21},${image.m22},${image.m31*cellSize},${-image.m32*cellSize}) translate(-50%,-50%)`
  } : undefined} />)}</>;
const MapPreviewSprite = ({ item, visual, cellSize, color }) => {
  if (item.kind === 'decal')
    return <span style={{ transform: `rotate(${-(item.rotation || 0)}deg)` }}><Sprite images={visual?.images} native cellSize={cellSize} color={color} /></span>;
  const origin = item.kind === 'tile' ? -.5 : 0;
  const images = spriteLayers({ ...item, x: origin, y: origin }, visual).filter(({ image }) => image.url).map(layer => ({
    url: layer.image.url, native: true, width: layer.width * 32, height: layer.height * 32,
    m11: layer.a, m12: layer.b, m21: layer.c, m22: layer.d, m31: layer.x, m32: layer.y,
  }));
  return <span><Sprite images={images} native cellSize={cellSize} /></span>;
};

export const GridEditor = () => {
  const { data, act: backendAct } = useBackend();
  const sendRef = useRef(backendAct); sendRef.current = backendAct;
  const sendAct = useCallback((action, payload) => sendRef.current(action, payload), []);
  const uiScale = useEditorScale();
  const [activeToken, setActiveToken] = useState(data.activeEditorTab || data.token);
  const [shared, setShared] = useState({ brush: null, templateBrush: null, tool: 'select', category: 'tile', hotbarPage: 0,
    rotation: 0, color: '#ffffffff', cleanable: false, clipboard: [], copying: false });
  const clipboardRef = useRef([]), alphaMasks = useRef(new Map()), visualRegistry = useRef(new GridEditorVisuals());
  const scenePool = useRef(null);
  if (!scenePool.current) scenePool.current = new GridEditorScenePool();
  useEffect(() => () => scenePool.current.dispose(), []);
  const [dirty, setDirty] = useState({});
  const [closeRequests, setCloseRequests] = useState({});
  const tabs = data.editorTabs || (data.token ? { [data.token]: data } : {});
  useEffect(() => {
    if (shared.copying && !tabs[shared.copying.token]) setShared(previous => ({...previous, copying:false}));
  }, [tabs, shared.copying]);
  const entries = gridEditorTabEntries(tabs, data.editorTabOrder);
  const active = tabs[activeToken] ? activeToken : entries[0]?.[0];
  useEffect(() => { if (data.activeEditorTab) setActiveToken(data.activeEditorTab); }, [data.activeEditorTab]);
  const visuals = visualRegistry.current.update(tabs, shared.brush);
  useLayoutEffect(() => scenePool.current.setActive(active), [active]);
  const markDirty = useCallback((token, value) => setDirty(previous => previous[token] === value ? previous : { ...previous, [token]: value }), []);
  useInterfaceStyleGuard(entries.some(([token]) => dirty[token]));
  const activate = token => { setActiveToken(token); sendAct('activateTab', { tabToken: token }); };
  const tabBar = useMemo(() => <nav className="GridEditor__tabs" role="tablist" aria-label="Открытые гриды">
    {entries.map(([token, tab]) => <div key={token} className={`GridEditor__tab ${token === active ? 'active' : ''}`}><button role="tab" aria-selected={token === active}
      className={token === active ? 'active' : ''} title={tab.sourcePath || `Grid #${tab.grid}`} onClick={() => activate(token)}>
      <span>{tab.gridName || `Grid #${tab.grid}`}</span>{dirty[token] && <span aria-label="Есть изменения">●</span>}
    </button><button aria-label={`Закрыть вкладку ${tab.gridName || tab.grid}`} onClick={() => {
      activate(token); setCloseRequests(previous => ({ ...previous, [token]: (previous[token] || 0) + 1 }));
    }}>×</button></div>)}
  </nav>, [tabs, data.editorTabOrder, active, dirty, sendAct]);
  if (!entries.length) return <div className="GridEditor"><header role="status">Загрузка карт…</header></div>;
  return entries.map(([token, tab]) => <GridEditorTab key={token} data={tab} active={token === active}
    sendAct={sendAct} shared={shared} setShared={setShared} clipboardRef={clipboardRef} visuals={visuals}
    alphaMasks={alphaMasks} scenePool={scenePool.current} uiScale={uiScale} tabBar={token === active && entries.length > 1 ? tabBar : null}
    closeRequest={closeRequests[token]} markDirty={markDirty} />);
};

const GridEditorTab = memo(({ sendAct, markDirty, ...props }) => {
  const token = props.data.token;
  const act = useCallback((action, payload) => sendAct(action, { ...payload, tabToken: token }), [sendAct, token]);
  const onDirty = useCallback(value => markDirty(token, value), [markDirty, token]);
  return <GridEditorWorkspace {...props} sendAct={act} onDirty={onDirty} />;
});

const GridEditorWorkspace = ({ data, sendAct, active, shared, setShared, clipboardRef, visuals, alphaMasks, scenePool, tabBar, uiScale, onDirty, closeRequest }) => {
  const sharedField = key => [shared[key], value => setShared(previous => ({ ...previous,
    [key]: typeof value === 'function' ? value(previous[key]) : value }))];
  const failureTitle = useRef('Действие не выполнено');
  const act = (action, payload) => {
    if (action === 'applyStart') failureTitle.current = payload?.purpose === 'copy' ? 'Не удалось скопировать фрагмент' :
      payload?.purpose === 'template' ? 'Не удалось сохранить шаблон' : 'Не удалось применить изменения';
    else if (action === 'setGridEnvironment') failureTitle.current = 'Не удалось изменить настройки грида';
    else if (action === 'fillAtmos') failureTitle.current = 'Не удалось заполнить атмосферу';
    else if (action === 'diagnoseAtmos') failureTitle.current = 'Не удалось проверить герметичность';
    else if (action === 'download') failureTitle.current = payload?.scope === 'grid' ? 'Не удалось сохранить grid' : 'Не удалось сохранить карту';
    else if (action === 'draftFileStart') failureTitle.current = 'Не удалось сохранить черновик grid';
    else if (action === 'favorite') failureTitle.current = 'Не удалось сохранить избранное';
    else if (action === 'hotbarSet') failureTitle.current = 'Не удалось сохранить hotbar';
    else if (action === 'deleteTemplate') failureTitle.current = 'Не удалось удалить шаблон';
    sendAct(action, payload);
  };
  const [mirror, setMirror] = useState({ enabled: false, axis: 'x', center: (data.gridX || 0) + (data.gridWidth || data.width || 16) / 2 });
  const mirrorPairs = useRef(new Map()), selectionRegion = useRef(null);
  const [baseline, setBaseline] = useState(data.items || []);
  const resizeGrid = useRef(null);
  const [expansion, setExpansion] = useState({ left: 0, right: 0, bottom: 0, top: 0 });
  const [localEdits, setLocalEdits] = useState([]);
  const editsRef = useRef([]), patchCursor = useRef(0), serverArea = useRef(null);
  const replaceEdits = edits => { editsRef.current = edits; setLocalEdits(edits); };
  const [draft, setDraft] = useState(data.items || []);
  const [undo, setUndo] = useState([]), [redo, setRedo] = useState([]);
  const [selected, setSelected] = useState([]);
  const [copyMatches, setCopyMatches] = useState(null);
  const [copyRadius, setCopyRadius] = useState('10');
  const selectionIds = useMemo(() => new Set(selected), [selected]);
  const [movePreview, setMovePreview] = useState(null);
  const [decalMode, setDecalMode] = useState(false), [z, setZ] = useState(0);
  const [sharedBrush, setBrush] = sharedField('brush'), [sharedTool, setTool] = sharedField('tool');
  const brush = sharedBrush && (sharedBrush.kind === 'decal') === decalMode ? sharedBrush : null;
  const tool = decalMode && sharedTool === 'route' || sharedBrush && !brush && ['brush', 'line'].includes(sharedTool)
    ? 'select' : sharedTool;
  const [category, setCategory] = sharedField('category'), [query, setQuery] = useState('');
  const [catalogOpen, setCatalogOpen] = useState(false);
  const [activePanel, setActivePanel] = useState(() => window.innerWidth >= 700 ? 'layers' : null);
  const referenceOpen = activePanel === 'reference' && !catalogOpen;
  const panel = useRef(null);
  const panelGroup = !activePanel || activePanel === 'issues' ? activePanel :
    ['layers', 'networks', 'atmos'].includes(activePanel) ? 'layers' : 'properties';
  const [requestedPage, setPage] = sharedField('hotbarPage');
  // Older wide windows could save entries past slot 30. Keep their original slot IDs.
  const pageCount = (data.hotbar || []).reduce((count, entry) => Math.max(count, Math.floor(entry.slot / pageSize) + 1), 3);
  const page = Math.min(requestedPage, pageCount - 1);
  const [hotbarDrop, setHotbarDrop] = useState(null);
  const catalogDrag = useRef(null), suppressCatalogClick = useRef(false);
  const [draggedBrush, setDraggedBrush] = useState(null);
  useEffect(() => { catalogDrag.current = null; setDraggedBrush(null); setHotbarDrop(null); }, [data.token]);
  useLayoutEffect(() => {
    if (panel.current) panel.current.scrollTop = 0;
  }, [activePanel]);
  const [radarColorDraft, setRadarColorDraft] = useState(null);
  const [gridNameDraft, setGridNameDraft] = useState(null), [gridNameSaving, setGridNameSaving] = useState(false);
  const gridName = gridNameDraft ?? data.gridName ?? '';
  useEffect(() => { setRadarColorDraft(null); }, [data.token, data.radarColor]);
  useEffect(() => { setGridNameDraft(null); setGridNameSaving(false); }, [data.token]);
  useEffect(() => { setGridNameDraft(previous => previous?.trim() === (data.gridName || '') ? null : previous); }, [data.gridName]);
  useEffect(() => {
    setGridNameSaving(false);
    if (data.gridNameError) setFailure({ title: 'Не удалось переименовать grid', message: data.gridNameError });
  }, [data.gridNameResultVersion]);
  const saveGridName = () => {
    if (!gridName.trim() || gridName.trim() === (data.gridName || '') || pending || gridNameSaving) return;
    setGridNameSaving(true); act('setGridName', { name: gridName.trim() });
  };
  const openCatalog = nextCategory => {
    setCatalogOpen(true);
    if (nextCategory) { setCategory(nextCategory); setQuery(''); }
  };
  const showPanel = id => { setActivePanel(id); setCatalogOpen(false); };
  const togglePanel = id => showPanel(activePanel === id && !catalogOpen ? null : id);
  useEffect(() => { if (tool === 'route') { setActivePanel('networks'); setCatalogOpen(false); } }, [tool]);
  const [zoom, setZoom] = useState(1), [gridLines, setGridLines] = useState(true);
  const requestedZoom = useRef(1), zoomCenter = useRef(null), settledCamera = useRef(null);
  const [layers, setLayers] = useState(() => Object.fromEntries(visibilityLayers.map(([id]) => [id, true])));
  const [rotation, setRotation] = sharedField('rotation'), [color, setColor] = sharedField('color');
  const [cleanable, setCleanable] = sharedField('cleanable');
  const [emptyDecalLayers, setEmptyDecalLayers] = useState([0]);
  const decalCounts = useMemo(() => {
    const counts = new Map();
    if (decalMode) for (const item of draft) {
      if (item.kind !== 'decal') continue;
      const layer = item.z || 0;
      counts.set(layer, (counts.get(layer) || 0) + 1);
    }
    return counts;
  }, [draft, decalMode]);
  const decalLayers = [...new Set([...emptyDecalLayers, z, ...decalCounts.keys()])].sort((a, b) => a - b);
  const chooseLayer = value => {
    setZ(value); setSelected([]); selectionRegion.current = null; setContextMenu(null);
    gesture.current = null; setMovePreview(null); setRubberband(null); setPreviewCells([]);
  };
  const setDecalEditing = enabled => {
    if (enabled === decalMode) return;
    if (enabled) route.reset();
    setDecalMode(enabled);
    chooseLayer(z);
    setBrush(null); setTemplateBrush(null); setTool('select');
  };
  const [hover, setHover] = useState(null), [previewCells, setPreviewCells] = useState([]);
  const [rubberband, setRubberband] = useState(null), [contextMenu, setContextMenu] = useState(null), [failure, setFailure] = useState(null);
  const atmosRefresh=useRef(null),atmosQueuedAt=useRef(0),atmosEpoch=useRef(data.token);
  const [atmosFillRequested,setAtmosFillRequested]=useState(false);
  const [atmosMode, setAtmosMode] = useState(false), [atmosBusy, setAtmosBusy] = useState(false);
  const [before, setBefore] = useState(false), [pending, setPending] = useState(false), [confirmClose, setConfirmClose] = useState(false);
  const [sceneProgress, setSceneProgress] = useState({ label: 'Подготовка карты', done: 0, total: 1, blocking: true });
  const [sceneAttempt, setSceneAttempt] = useState(0);
  const [showProgress, setShowProgress] = useState(false);
  const sceneBusy = !!sceneProgress;
  useEffect(() => {
    setShowProgress(false);
    if (!sceneBusy) return;
    const timer = setTimeout(() => setShowProgress(true), 2000);
    return () => clearTimeout(timer);
  }, [sceneBusy, data.token, sceneAttempt]);
  const [clipboard, setClipboard] = sharedField('clipboard');
  const [copying, setCopying] = sharedField('copying');
  const [templateBrush, setTemplateBrush] = sharedField('templateBrush'), [templateName, setTemplateName] = useState('');
  const viewport = useRef(null), canvas = useRef(null), gesture = useRef(null), current = useRef(draft);
  const root = useRef(null), dividerDrag = useRef(null);
  const [panelWidths, setPanelWidths] = useState({ left: 330, right: 252 });
  const panelWidth = (side, value = panelWidths[side]) => {
    const maximum = root.current.clientWidth - (side === 'right' && window.innerWidth >= 700 ? 240 : 72);
    return Math.max(180, Math.min(maximum, value));
  };
  const startResize = (side, event) => {
    if (event.button !== 0) return;
    event.preventDefault(); event.stopPropagation();
    dividerDrag.current = { side, x: event.clientX, width: panelWidth(side), previous: { ...panelWidths } };
    event.currentTarget.setPointerCapture(event.pointerId);
  };
  const moveResize = event => {
    const active = dividerDrag.current; if (!active) return;
    const delta = (event.clientX - active.x) * (active.side === 'left' ? 1 : -1);
    const width = panelWidth(active.side, active.width + delta);
    setPanelWidths(previous => ({ ...previous, [active.side]: width }));
  };
  const endResize = (event, cancel = false) => {
    if (cancel && dividerDrag.current) setPanelWidths(dividerDrag.current.previous);
    dividerDrag.current = null;
    if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId);
  };
  const divider = side => <div role="separator" aria-label={side === 'left' ? 'Ширина каталога' : 'Ширина свойств'} aria-orientation="vertical"
    className={`GridEditor__divider ${side}`} tabIndex={0} onPointerDown={event => startResize(side, event)} onPointerMove={moveResize}
    onPointerUp={event => endResize(event)} onPointerCancel={event => endResize(event, true)}
    onKeyDown={event => { if (!['ArrowLeft', 'ArrowRight'].includes(event.key)) return; event.preventDefault();
      const direction = (event.key === 'ArrowRight' ? 1 : -1) * (side === 'left' ? 1 : -1);
      const width = panelWidth(side, panelWidth(side) + direction * 16);
      setPanelWidths(previous => ({ ...previous, [side]: width })); }} />;
  const [view, setView] = useState({ left: 0, top: 0, width: 1, height: 1 });
  const measureView = () => {
    const node = viewport.current; if (!node?.clientWidth || !node.clientHeight) return;
    const bounds = node.getBoundingClientRect(), plan = canvas.current.getBoundingClientRect();
    const left = bounds.left - plan.left, top = bounds.top - plan.top;
    setView(previous => previous.left === left && previous.top === top && previous.width === node.clientWidth && previous.height === node.clientHeight ? previous :
      { left, top, width: node.clientWidth, height: node.clientHeight });
  };
  useEffect(() => {
    const observer = new ResizeObserver(measureView); observer.observe(viewport.current); measureView();
    return () => observer.disconnect();
  }, []);
  const counter = useRef(0);
  const upload = useRef(null);
  const draftFile = useRef(null);
  const [exporting, setExporting] = useState(false);
  const space = useRef(false);
  const buildingPasteKey = useRef(false);
  const clipboardVisualQueue = useRef(null);
  const deleteHold = useRef(false), [deleteHeld, setDeleteHeld] = useState(false);
  const selectHold = useRef(false), [selectHeld, setSelectHeld] = useState(false);
  const selectShortcutItem = useRef(null);
  const activeTool = selectHeld || gesture.current?.selectArea || gesture.current?.ids ? 'select' : tool;
  const keyboardPan = useRef({ keys: new Set(), shift: false, frame: null, time: 0 });
  const stopKeyboardPan = () => {
    const pan = keyboardPan.current; pan.keys.clear();
    if (pan.frame !== null) cancelAnimationFrame(pan.frame);
    pan.frame = null; pan.time = 0;
  };
  const panFrame = time => {
    const pan = keyboardPan.current; pan.frame = null;
    if (!pan.keys.size || gesture.current || document.hidden || document.activeElement?.closest('input:not([type=checkbox]),textarea,select,[contenteditable=true],[role=separator],[role=combobox],[role=slider]')) { stopKeyboardPan(); return; }
    const dx = Number(pan.keys.has('ArrowRight')) - Number(pan.keys.has('ArrowLeft'));
    const dy = Number(pan.keys.has('ArrowDown')) - Number(pan.keys.has('ArrowUp'));
    const distance = Math.min(50, Math.max(0, time - pan.time)) / 1000 * 600 * (pan.shift ? 4 : 1);
    pan.time = time;
    const length = Math.hypot(dx, dy) || 1;
    viewport.current.scrollLeft += dx / length * distance;
    viewport.current.scrollTop += dy / length * distance;
    pan.frame = requestAnimationFrame(panFrame);
  };
  useEffect(() => { stopKeyboardPan(); }, [data.token, failure, contextMenu, confirmClose]);
  useEffect(() => () => stopKeyboardPan(), []);
  const lastPointer = useRef(null), editingLocked = useRef(false);
  const shiftHeld = useRef(false), [pointer, setPointer] = useState(null);
  const [shift, setShift] = useState(false), [panning, setPanning] = useState(false);
  const [catalogRows, setCatalogRows] = useState([]), [catalogScroll, setCatalogScroll] = useState(0);
  const catalogView = useRef(null), requestedPages = useRef(new Set()), catalogRequest = useRef(null);
  const catalogScrolledAt = useRef(0);
  const [catalogSize, setCatalogSize] = useState({ width: 0, height: 0 });
  useLayoutEffect(() => {
    const node = catalogView.current;
    if (!active || !catalogOpen || !node) return;
    const measure = () => setCatalogSize({ width: node.clientWidth, height: node.clientHeight });
    const observer = new ResizeObserver(measure);
    observer.observe(node);
    measure();
    return () => observer.disconnect();
  }, [active, catalogOpen]);
  // One extra row in each direction keeps scrolling smooth without mounting the whole catalog.
  const rowHeight = Math.round(98 * uiScale.percent / 100);
  const columns = Math.max(1, Math.floor(catalogSize.width / rowHeight));
  const catalogStart = Math.max(0, Math.floor(catalogScroll / rowHeight) - 1) * columns;
  // Limit synchronous sprite extraction in the client to a few rows of decals.
  const catalogPageSize = category === 'decal' ? 12 : 48;
  const catalogCount = data.catalogCategory === category && data.catalogQuery === query ? data.catalogCount || 0 : 0;
  const catalogEnd = Math.min(catalogCount, (Math.ceil((catalogScroll + catalogSize.height) / rowHeight) + 1) * columns);
  const baseArea = useMemo(() => ({ x: data.x || 0, y: data.y || 0, width: data.width || 16, height: data.height || 16 }), [data.x, data.y, data.width, data.height]);
  const area = useMemo(() => {
    const shared = { ...expansion };
    for (const peer of data.peerDrafts || []) for (const side of ['left', 'right', 'bottom', 'top']) {
      const value = peer.expansion?.[side] || 0;
      if (value) shared[side] = shared[side] ? Math.max(shared[side], value) : value;
    }
    return { x: baseArea.x - shared.left, y: baseArea.y - shared.bottom,
      width: Math.max(1, baseArea.width + shared.left + shared.right), height: Math.max(1, baseArea.height + shared.bottom + shared.top) };
  }, [baseArea, expansion, data.peerDrafts]);
  const previousArea = useRef(area);
  useLayoutEffect(() => {
    const previous = previousArea.current;
    if (viewport.current) {
      viewport.current.scrollLeft += (previous.x - area.x) * cellSize;
      viewport.current.scrollTop += (area.y + area.height - previous.y - previous.height) * cellSize;
    }
    previousArea.current = area; measureView();
  }, [area]);
  const gridBounds = { x: data.gridX || 0, y: data.gridY || 0, width: data.gridWidth || 0, height: data.gridHeight || 0 };
  const cellSize = 32 * zoom;
  const itemChanges = localEdits.length;
  const changes = itemChanges + (Object.values(expansion).some(Boolean) ? 1 : 0);
  const validationIssues = useMemo(() => draftIssues(draft, area, new Set(localEdits.map(item => item.id))), [draft, area, localEdits]);
  const exportIssues = data.exportIssues || [];
  const issues = useMemo(() => [...validationIssues, ...exportIssues], [validationIssues, data.exportIssues]);
  const errors = validationIssues[0]?.message || '';
  const showIssue = issue => {
    setFailure(null); setActivePanel('issues'); setCatalogOpen(false);
    if (!issue.located || !viewport.current) return;
    setSelected(draft.some(item => item.id === issue.id) ? [issue.id] : []);
    viewport.current.scrollLeft = (issue.x + .5 - area.x) * cellSize;
    viewport.current.scrollTop = (area.y + area.height - issue.y - .5) * cellSize;
  };
  const locked = before || pending || gridNameSaving || data.downloading || exporting || sceneProgress?.blocking;
  editingLocked.current=locked;
  const atmosCells = data.atmosCells || [];
  const atmosIndex = useMemo(() => new Map(atmosCells.map(cell => [`${cell.x}:${cell.y}`, cell])), [data.atmosCells]);
  const atmosCurrent = data.atmosToken === data.token && data.atmosPatchVersion === (data.patchVersion || 0) && !changes && !pending;
  const hoverAtmos = hover && data.atmosToken === data.token ? atmosIndex.get(`${hover.x}:${hover.y}`) : null;
  const atmosLeaks = useMemo(() => atmosCells.filter(cell => cell.leaks), [data.atmosCells]);
  const requestAtmos = (fill = false) => { clearTimeout(atmosRefresh.current);atmosQueuedAt.current=0;setAtmosFillRequested(fill);setAtmosBusy(true); act(fill ? 'fillAtmos' : 'diagnoseAtmos', {}); };
  // Keep the previous successful overlay visible while a new diagnosis is pending.
  // Coalesce rapid edits/world patches; diagnostics always inspect the applied map.
  useEffect(() => {
    if(atmosEpoch.current!==data.token){atmosEpoch.current=data.token;atmosQueuedAt.current=0;}
    if (!atmosMode || pending) {atmosQueuedAt.current=0;return;}
    const now=performance.now();if(!atmosQueuedAt.current)atmosQueuedAt.current=now;
    // Under continuous activity still refresh at least every two seconds.
    const delay=Math.min(750,Math.max(0,2000-(now-atmosQueuedAt.current)));
    atmosRefresh.current=setTimeout(()=>requestAtmos(),delay);
    return ()=>clearTimeout(atmosRefresh.current);
  }, [atmosMode, pending, data.token, data.patchVersion]);
  useEffect(() => setAtmosBusy(false), [data.atmosVersion, data.resultVersion]);
  const reference = useGridEditorReference({ data, act, area, viewport, canvas, cellSize, blocked: selectHeld || deleteHeld || panning || before || pending, onFailure: message => setFailure({ title: 'Не удалось вставить скриншот', message }) });
  const displayed = before ? baseline : draft;
  const visual = (item) => visuals.get(`${item.kind}:${item.prototype}`);
  const spatial = useRef(null);
  if (active && (spatial.current?.items !== displayed || spatial.current?.visuals !== visuals))
    spatial.current = { items: displayed, visuals, index: spatial.current?.visuals === visuals
      ? updateItemIndex(spatial.current.index, displayed, visual) : indexItems(displayed,visual) };
  const spatialIndex = spatial.current?.index;
  useEffect(() => {
    if (!active) return;
    for (const entry of visuals.values()) for (const url of spriteUrls(entry)) {
      if (!url || alphaMasks.current.has(url)) continue;
      alphaMasks.current.set(url, null);
      const image = new Image();
      image.onload = () => {
        try { const buffer = document.createElement('canvas'); buffer.width = image.width; buffer.height = image.height;
          const context = buffer.getContext('2d'); context.drawImage(image, 0, 0);
          alphaMasks.current.set(url, { width: image.width, height: image.height, bytes: context.getImageData(0, 0, image.width, image.height).data });
        } catch { /* Missing masks fall back to the visible sprite bounds. */ }
      };
      image.src = url;
    }
  }, [active, visuals]);
  const opaque = (images, u, v) => !images.length || images.some(({ url, native }) => {
    const mask = alphaMasks.current.get(url); if (!mask) return true;
    if(native)return mask.bytes[(Math.floor(v*mask.height)*mask.width+Math.floor(u*mask.width))*4+3]>16;
    const scale = Math.max(mask.width, mask.height), x = (u - .5) * scale + mask.width / 2, y = (v - .5) * scale + mask.height / 2;
    return x >= 0 && y >= 0 && x < mask.width && y < mask.height && mask.bytes[(Math.floor(y) * mask.width + Math.floor(x)) * 4 + 3] > 16;
  });
  const pointAt = event => { const rect = canvas.current.getBoundingClientRect(); return { x: area.x + (event.clientX - rect.left) / cellSize, y: area.y + area.height - (event.clientY - rect.top) / cellSize }; };
  const nextId = () => `new_${data.token}_${Date.now()}_${counter.current++}`;
  const update = (next, restore = false, duplicate = true) => {
    if (restore) { current.current = next; setDraft(next); return; }
    const previous = gesture.current?.ids ? gesture.current.original : current.current;
    if (duplicate) next = mirrorChanges(previous, next, mirror, area, nextId, mirrorPairs.current, id => !!visuals.get(`entity:${id}`)?.diagonal);
    next = replaceConflicts(previous, next, id => !!visuals.get(`entity:${id}`)?.exclusive || visuals.get(`entity:${id}`)?.category === 'wall');
    if (decalMode) next = scopeDecalChanges(previous, next, z);
    const supported = decalMode ? next : ensureWallFloors(next, id => visuals.get(`entity:${id}`)?.category === 'wall', baseline, id => !!visuals.get(`entity:${id}`)?.diagonal, current.current);
    replaceEdits(trackLocalEdits(current.current, supported, editsRef.current));
    current.current = supported; setDraft(supported);
  };
  const remember = (edits = editsRef.current) => { setUndo((history) => [...history.slice(-49), { edits, expansion: { ...expansion }, scope: decalMode ? z : null }]); setRedo([]); };
  const change = (next, duplicate = true) => { if (sameDraft(next, current.current)) return; remember(); update(next, false, duplicate); };
  const route = useGridEditorRoutes({token:data.token, act, items:draft, area, nextId, locked, toCell:event=>at(event),canvas,
    layers, activate:()=>setTool('route'), isPanning:()=>space.current, devices:data.routeDevices || [],
    commit:result=>{change(result.items,false);setSelected([]);},fail:message=>setFailure({title:'Не удалось проложить трассу',message})});
  const focusedNetwork = tool === 'route' && !before ? route.profile.id : null;
  const sceneLayers = useMemo(() => focusedNetwork ? { ...layers, networkProfile: focusedNetwork } : layers, [layers, focusedNetwork]);
  const editLayers = useMemo(() => decalMode ? { decal: layers.decal, decalZ: z } : sceneLayers, [decalMode, layers.decal, sceneLayers, z]);
  const editable = item => editableItem(item, editLayers, visual(item));
  const underPointer = point => itemsAtPoint(nearbyItems(spatialIndex, point), point, editLayers, visual, opaque);
  useLayoutEffect(() => {
    setSelected(ids => {
      if (!ids.length) return ids;
      const selectedIds = new Set(ids);
      const hidden = current.current.filter(item => selectedIds.has(item.id) && !visibleItem(item, sceneLayers, visual(item)));
      if (!hidden.length) return ids;
      const hiddenIds = new Set(hidden.map(item => item.id));
      return ids.filter(id => !hiddenIds.has(id));
    });
  }, [sceneLayers, visuals]);
  const sharedEdits=useMemo(()=>{
    if(!route.editing)return localEdits;
    try {
      let serial=0;const preview=route.previewItems(()=>`new_route_${data.token}_${serial++}`);
      const result=new Map(localEdits.map(item=>[item.id,item]));
      for(const item of makePatch(draft,preview.items))result.set(item.id,item);
      return [...result.values()];
    } catch { return localEdits; }
  },[route.graph,route.profile.id,route.capped,localEdits,draft,data.token]);
  const peerDrafts = useGridEditorPeers({ data, act, edits: sharedEdits, visuals, expansion });
  useEffect(() => {
    const merged = collaborativeDraft(baseline, data.peerDrafts || [], editsRef.current,
      id => !!visuals.get(`entity:${id}`)?.exclusive || visuals.get(`entity:${id}`)?.category === 'wall');
    update(merged, true);
    if (gesture.current?.original) gesture.current.original = merged;
  }, [data.peerDrafts, baseline]);
  useEffect(() => { onDirty(changes > 0 || route.editing || pending || exporting || !!data.downloading); },
    [changes, route.editing, pending, exporting, data.downloading]);
  const startGridResize = (sides, event) => {
    if (locked || decalMode || event.button !== 0) return;

    event.preventDefault(); event.stopPropagation(); remember();
    resizeGrid.current = { sides, x: event.clientX, y: event.clientY, expansion: { ...expansion }, cellSize };
    event.currentTarget.setPointerCapture(event.pointerId);
  };
  const moveGridResize = event => {
    const drag = resizeGrid.current; if (!drag) return;
    event.stopPropagation();
    const dx = Math.round((event.clientX - drag.x) / drag.cellSize), dy = Math.round((event.clientY - drag.y) / drag.cellSize);
    const next = resizeExpansion(baseArea, drag.expansion, drag.sides, dx, dy, current.current);
    setExpansion(next);
  };
  const endGridResize = (event, cancel = false) => {
    event.stopPropagation();
    if (cancel && resizeGrid.current) setExpansion(resizeGrid.current.expansion);
    resizeGrid.current = null;
    if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId);
  };
  const search = (page = 0) => act('search', { category, query, page, pageSize: catalogPageSize });
  const hydrated = useRef(false);
  useEffect(() => {
    const first = !hydrated.current, applied = (data.lastAppliedVersion || 0) > patchCursor.current;
    const recovery = data.draftRecovery || {}, items = data.items || [];
    const edits = first || applied ? copyItems(recovery.edits || []) : editsRef.current;
    const nextExpansion = first || applied ? { left: 0, right: 0, bottom: 0, top: 0, ...recovery.expansion }
      : rebaseExpansion(serverArea.current || baseArea, baseArea, expansion);
    hydrated.current = true;
    if (first || applied) { setUndo([]); setRedo([]); setSelected([]); mirrorPairs.current.clear(); setBefore(false); }
    setBaseline(items); replaceEdits(edits); setExpansion(nextExpansion);
    patchCursor.current = data.snapshotPatchVersion || 0; serverArea.current = baseArea;
    update(collaborativeDraft(items, data.peerDrafts || [], edits,
      id => !!visuals.get(`entity:${id}`)?.exclusive || visuals.get(`entity:${id}`)?.category === 'wall'), true);
    setPending(false); setExporting(false); draftFile.current = null;
    if (copying?.token === data.token) setCopying(false);
    gesture.current = null; setMovePreview(null); setPreviewCells([]); setRubberband(null); setContextMenu(null); setFailure(null); upload.current = null;
    act('patchAck', { version: patchCursor.current });
  }, [data.token, data.snapshotId]);
  useEffect(() => {
    if (!data.patchVersion || data.patchVersion <= patchCursor.current) return;
    const batches = data.patchBatches || [{ version: data.patchVersion, applied: !!data.patchApplied,
      items: data.patchItems || [], removed: data.patchRemoved || [], ...baseArea }];
    let next = new Map(baseline.map(item => [item.id, item]));
    let edits = editsRef.current, nextExpansion = expansion, previousArea = serverArea.current || baseArea;
    let history = undo, future = redo, applied = false;
    for (const batch of batches) {
      if (batch.version <= patchCursor.current) continue;
      edits = discardSuperseded(edits, batch.superseded || []);
      const discard = snapshots => snapshots.map(snapshot => ({ ...snapshot, edits: discardSuperseded(snapshot.edits, batch.superseded || []) }));
      history = discard(history); future = discard(future);
      for (const { id } of batch.removed) next.delete(id);
      for (const item of batch.items) next.set(item.id, item);
      const bounds = { x: batch.x, y: batch.y, width: batch.width, height: batch.height };
      if (batch.applied) {
        edits = batch.failedItems || []; nextExpansion = { left: 0, right: 0, bottom: 0, top: 0 };
        history = []; future = []; applied = true;
      } else {
        nextExpansion = rebaseExpansion(previousArea, bounds, nextExpansion);
        const rebaseHistory = snapshots => snapshots.map(snapshot => ({ ...snapshot,
          expansion: rebaseExpansion(previousArea, bounds, snapshot.expansion) }));
        history = rebaseHistory(history); future = rebaseHistory(future);
      }
      previousArea = bounds; patchCursor.current = batch.version;
    }
    serverArea.current = previousArea;
    const items = [...next.values()], merged = collaborativeDraft(items, data.peerDrafts || [], edits, id => !!visuals.get(`entity:${id}`)?.exclusive || visuals.get(`entity:${id}`)?.category === 'wall');
    setBaseline(items); replaceEdits(edits); update(merged, true); setExpansion(nextExpansion);
    setUndo(history); setRedo(future);
    const remaining = new Set(merged.map(item => item.id));
    setSelected(ids => ids.filter(id => remaining.has(id)));
    if (gesture.current?.original) gesture.current.original = merged;
    if (applied) { setPending(false); upload.current = null; }
    act('patchAck', { version: patchCursor.current });
  }, [data.patchVersion, data.snapshotId]);
  useEffect(() => {
    setPending(false);
    if (data.success === false && data.status) {
      if (copying?.token === data.token) setCopying(false);
      setFailure({ title: failureTitle.current, message: data.status });
    }
  }, [data.resultVersion]);
  useEffect(() => {
    const transfer = draftFile.current;
    if (transfer && data.draftFileId === transfer.id && data.draftFileNext < transfer.chunks.length)
      act('draftFileChunk', { id: transfer.id, index: data.draftFileNext, text: transfer.chunks[data.draftFileNext] });
  }, [data.draftFileId, data.draftFileNext]);
  useEffect(() => {
    if (draftFile.current?.id !== data.draftFileFinished) return;
    draftFile.current = null; setExporting(false);
  }, [data.draftFileFinished]);
  const downloadDraft = () => {
    if (draftFile.current || data.downloading) return;
    try {
      const yaml = exportGridDraft(current.current, gridBounds, expansion, {
        gridName: data.gridName,
        alwaysPowered: !!data.alwaysPowered, forceGravity: !!data.forceGravity,
        safeAtmosphere: !!data.safeAtmosphere, apartmentProtected: !!data.apartmentProtected,
      });
      const id = `${Date.now()}_${counter.current++}`, chunks = draftFileChunks(yaml);
      draftFile.current = { id, chunks }; setExporting(true);
      act('draftFileStart', { id, length: yaml.length, chunks: chunks.length });
    } catch (error) { setFailure({ title: 'Не удалось сохранить черновик grid', message: error.message }); }
  };
  useEffect(() => {
    const transfer = upload.current;
    if (transfer && data.uploadId === transfer.id && data.uploadNext < transfer.chunks.length)
      act('applyChunk', { id: transfer.id, index: data.uploadNext, [transfer.encoding ? 'text' : 'items']: transfer.chunks[data.uploadNext] });
  }, [data.uploadId, data.uploadNext]);
  const startTransfer = (items, purpose = 'apply', name = '', systemClipboard = false) => {
    const id = `${Date.now()}_${counter.current++}`;
    let transfer;
    try { transfer = gridEditorTransfer(items); }
    catch (error) { setPending(false); setCopying(false); setFailure({title:'Не удалось передать сцену', message:error.message}); return; }
    const {encoding, chunks} = transfer;
    upload.current = { id, chunks, encoding }; setPending(true);
    act('applyStart', { id, count: items.length, chunks: chunks.length, encoding, purpose, name, systemClipboard,
      ...(purpose === 'apply' ? { expansion: { left: baseArea.x - area.x, right: area.x + area.width - baseArea.x - baseArea.width, bottom: baseArea.y - area.y, top: area.y + area.height - baseArea.y - baseArea.height } } : {}) });
    return id;
  };
  const apply = () => {
    const baselineIds = new Set(baseline.map(i => i.id));
    const normalized = current.current.map(i => i.kind !== 'tile' && !baselineIds.has(i.id) && !i.id.startsWith('new_') ? { ...i, id: nextId() } : i);
    update(normalized);
    startTransfer(editsRef.current);
  };
  useEffect(() => {
    requestedPages.current.clear(); catalogRequest.current = 0; setCatalogRows([]); setCatalogScroll(0);
    if (catalogView.current) catalogView.current.scrollTop = 0;
  }, [category, query]);
  useEffect(() => {
    if (!active || !catalogOpen || category === 'templates' || requestedPages.current.has(0)) return;
    const timer = setTimeout(() => { requestedPages.current.add(0); search(); }, 180);
    return () => clearTimeout(timer);
  }, [active, catalogOpen, category, query]);
  useEffect(() => {
    if (category !== 'favorites') return;
    requestedPages.current.clear();
    if (!active || !catalogOpen) return;
    const page = Math.floor(catalogStart / catalogPageSize);
    requestedPages.current.add(page); catalogRequest.current = page; search(page);
  }, [data.favorites]);
  useEffect(() => {
    if (data.catalogCategory !== category || data.catalogQuery !== query) return;
    if (catalogRequest.current === data.catalogPage) catalogRequest.current = null;
    setCatalogRows(previous => { const next = [...previous]; (data.catalog || []).forEach((entry, index) => { next[(data.catalogPage || 0) * catalogPageSize + index] = entry; }); return next; });
  }, [data.catalog, data.catalogPage, data.catalogCategory, data.catalogQuery]);
  useEffect(() => {
    if (!active || !catalogOpen || catalogRequest.current !== null || category === 'templates' || data.catalogCategory !== category || data.catalogQuery !== query) return;
    const timer = setTimeout(() => {
      for (let page = Math.floor(catalogStart / catalogPageSize); page <= Math.floor(Math.max(0, catalogEnd - 1) / catalogPageSize); page++)
        if (!requestedPages.current.has(page)) { requestedPages.current.add(page); catalogRequest.current = page; search(page); break; }
    }, category === 'decal' ? Math.max(0, 40 - (performance.now() - catalogScrolledAt.current)) : 0);
    return () => clearTimeout(timer);
  }, [active, catalogOpen, catalogStart, catalogEnd, category, query, data.catalogCategory, data.catalogQuery, data.catalog]);
  const at = (event) => {
    const rect = canvas.current.getBoundingClientRect();
    return { x: area.x + Math.floor((event.clientX - rect.left) / cellSize),
      y: area.y + area.height - 1 - Math.floor((event.clientY - rect.top) / cellSize) };
  };
  const options = { rotation, color, z, cleanable, replace: true, isWall: (id) => visuals.get(`entity:${id}`)?.category === 'wall' };
  const paint = (cells) => { if (!brush || decalMode && brush.kind !== 'decal') return; update(stamp(current.current, cells.filter((cell) => inside(cell, area)), brush, options, nextId)); };
  const pickBrush = item => {
    setDecalEditing(item.kind === 'decal');
    const definition = visual(item);
    setBrush({ ...definition, id: item.prototype, kind: item.kind, name: definition?.name || item.prototype,
      category: definition?.category || item.kind, anchored: item.anchored,
      pipeLayer: item.pipeLayer >= 0 ? item.pipeLayer : definition?.pipeLayer });
    setRotation(item.rotation); setColor(item.color || '#ffffffff'); setZ(item.z || 0); setCleanable(item.cleanable);
    setTemplateBrush(null); setTool('brush');
  };
  const down = (event) => {
    const mode = selectHold.current ? 'select' : tool;
    if (event.button === 2) {
      event.preventDefault();
      if (['brush', 'line'].includes(mode) && (brush || templateBrush)) {
        if (gesture.current?.original) update(gesture.current.original);
        gesture.current = null; setPreviewCells([]); setRubberband(null); setPanning(false); setContextMenu(null);
        setBrush(null); setTemplateBrush(null); setSelected([]); setTool('select');
        if (canvas.current.hasPointerCapture(event.pointerId)) canvas.current.releasePointerCapture(event.pointerId);
        return;
      }
      if (['select', 'pan'].includes(mode)) {
        if (!selectHold.current) { setBrush(null); setTemplateBrush(null); }
        const cell = at(event); if (!inside(cell, area)) return;
        const entries = (spatialIndex.get(`${cell.x}:${cell.y}`) || []).filter(item => editable(item)).slice().reverse().sort((a, b) => drawOrder(b, visual(b)) - drawOrder(a, visual(a)));
        setHover(cell); setPointer(pointAt(event));
        const bounds = root.current.getBoundingClientRect();
        const pointed = underPointer(pointAt(event));
        const menu = { cell, ids: entries.map(item => item.id), item: pointed[0]?.id || entries[0]?.id,
          x: Math.max(175, Math.min(root.current.clientWidth - 175, event.clientX - bounds.left)),
          y: Math.max(150, Math.min(root.current.clientHeight - 155, event.clientY - bounds.top)) };
        setContextMenu(null);
        gesture.current = { context: menu, start: cell, px: event.clientX, py: event.clientY,
          moveIds: !locked && pointed.some(item => selectionIds.has(item.id)) ? selected : null };
        act('focus'); canvas.current.focus(); canvas.current.setPointerCapture(event.pointerId); return;
      }
      return;
    }
    setContextMenu(null);
    if (event.button === 1 || event.button === 0 && (space.current || mode === 'pan') && !deleteHold.current) {
      event.preventDefault(); act('focus'); canvas.current.focus(); setPanning(true);
      gesture.current = { pan: true, px: event.clientX, py: event.clientY, left: viewport.current.scrollLeft, top: viewport.current.scrollTop };
      canvas.current.setPointerCapture(event.pointerId); return;
    }
    if (locked || event.button !== 0) return;
    if (!decalMode && mode === 'route' && !selectHold.current && !deleteHold.current && !space.current) {
      event.preventDefault();act('focus');canvas.current.focus();const cell=at(event);if(inside(cell,area))route.edit(cell);return;
    }
    event.preventDefault(); act('focus'); canvas.current.focus();
    const cell = at(event); if (!inside(cell, area)) return;
    canvas.current.setPointerCapture(event.pointerId);
    if (deleteHold.current) {
      gesture.current = { start: cell, last: cell, original: current.current, erasing: true, clicked: underPointer(pointAt(event))[0]?.id };
      setRubberband(cellRectangle(cell, cell)); return;
    }
    const heldShift = event.shiftKey || shiftHeld.current;
    const pointed = underPointer(pointAt(event));
    const item = mode === 'select' && !heldShift && !selectHold.current ? pointed.find(item => selectionIds.has(item.id)) || pointed[0] : pointed[0];
    if (heldShift && item && mode !== 'select') {
      if (item) { setSelected(ids => ids.includes(item.id) ? ids.filter(id => id !== item.id) : [...ids, item.id]); if (!selectHold.current) setTool('select'); }
      return;
    }
    if (mode === 'pick') {
      if (item) pickBrush(item);
      return;
    }
    if (mode === 'select') {
      // pointerdown prevents the browser from clearing an old text selection.
      // Once the user selects on the map, Ctrl+C belongs to the canvas again.
      window.getSelection()?.removeAllRanges();
      selectShortcutItem.current = null;
      const ids = item ? heldShift ? selectionIds.has(item.id) ? selected.filter(id => id !== item.id) : [...selected, item.id] : [item.id] : heldShift ? selected : [];
      setSelected(ids);
      if (item?.kind === 'decal') { setColor(item.color || '#ffffffff'); setZ(item.z); setCleanable(item.cleanable); }
      gesture.current = { selectArea: true, start: cell, px: event.clientX, py: event.clientY,
        originalSelected: selected, additive: heldShift ? selected : [], copyItem: selectHold.current ? item : null };
      return;
    }
    if (templateBrush && tool === 'brush') {
      const templateItems = decalMode ? decalTemplate(templateBrush.items, z) : templateBrush.items;
      const projected = projectTemplate(templateItems, cell, rotation / 90);
      if (projected.some((item) => !inside(item, area))) return;
      change(insertTemplate(current.current, templateItems, cell, rotation / 90, nextId)); return;
    }
    if (!brush) return;
    gesture.current = { start: cell, last: cell, original: current.current, drawing: true };
    if (tool === 'brush') setRubberband(cellRectangle(cell, cell));
    if (tool === 'line') setPreviewCells([cell]);
  };
  const updatePointer = (event, cell) => {
    setHover(previous => inside(cell, area) ? previous?.x === cell.x && previous?.y === cell.y ? previous : cell : null);
    const point = pointAt(event);
    lastPointer.current = point; setPointer(point);
  };
  const move = (event) => {
    const active = gesture.current;
    if (active?.pan) {
      viewport.current.scrollLeft = active.left - (event.clientX - active.px);
      viewport.current.scrollTop = active.top - (event.clientY - active.py); return;
    }
    const cell = at(event);
    if (!active?.selectArea) updatePointer(event, cell);
    if (locked || !active) return;
    if (active.context) {
      if (Math.hypot(event.clientX - active.px, event.clientY - active.py) < 6) return;
      active.contextMoved = true;
      if (!active.moveIds) return;
      active.ids = active.moveIds; active.original = current.current;
      const cells = selectedItems.map(item => ({ x: Math.floor(item.x), y: Math.floor(item.y) }));
      active.bounds = cells.reduce((bounds, cell) => ({ left: Math.min(bounds.left, cell.x), right: Math.max(bounds.right, cell.x),
        bottom: Math.min(bounds.bottom, cell.y), top: Math.max(bounds.top, cell.y) }), { left: Infinity, right: -Infinity, bottom: Infinity, top: -Infinity });
      active.context = null;
    }
    if (active.selectArea && !active.selecting) {
      if (Math.hypot(event.clientX - active.px, event.clientY - active.py) < 6) return;
      active.selecting = true;
    }
    const bounded = { x: Math.max(area.x, Math.min(area.x + area.width - 1, cell.x)), y: Math.max(area.y, Math.min(area.y + area.height - 1, cell.y)) };
    if (active.lastMove?.x === bounded.x && active.lastMove?.y === bounded.y) return;
    active.lastMove = bounded;
    if (active.erasing) {
      active.last = bounded; setRubberband(cellRectangle(active.start, bounded));
    } else if (active.selectArea) {
      // Commit the selection once on release. Only the rectangle follows the mouse.
      setRubberband(cellRectangle(active.start, bounded));
    } else if (active.ids) {
      // Preview the offset only. Rebuilding/validating a large draft on every
      // mouse movement defeats the scene cache; commit once on pointer release.
      const dx = Math.max(area.x - active.bounds.left, Math.min(bounded.x - active.start.x, area.x + area.width - 1 - active.bounds.right));
      const dy = Math.max(area.y - active.bounds.bottom, Math.min(bounded.y - active.start.y, area.y + area.height - 1 - active.bounds.top));
      active.offset = { dx, dy }; setMovePreview(active.offset);
    }
    else if (active.drawing) {
      if (tool === 'brush') setRubberband(cellRectangle(active.start, bounded));
      if (tool === 'line') setPreviewCells(cellsBetween(active.start, bounded));
      active.last = bounded;
    }
  };
  const up = (event, cancel = false) => {
    const active = gesture.current; if (!active) return;
    if (active.context) {
      if (!cancel) move(event);
      if (active.context && !cancel && !active.contextMoved) setContextMenu(active.context);
    }
    if (active.context) { /* A click opens the menu; a drag never also opens it. */ }
    else if (active.selectArea) {
      if (cancel) setSelected(active.originalSelected);
      else {
        move(event);
        updatePointer(event, at(event));
        selectionRegion.current = null;
        if (active.selecting) {
          const rectangle = cellRectangle(active.start, active.lastMove || active.start);
          const ids = current.current.filter(item => inside(cellOf(item), rectangle) && editable(item)).map(item => item.id);
          if (!active.additive.length) selectionRegion.current = { rectangle, ids };
          setSelected(active.additive.length ? [...new Set([...active.additive, ...ids])] : ids);
        } else if (active.copyItem && !locked) copySelection([active.copyItem]);
      }
    } else if (!active.pan) {
      if (cancel) { update(active.original, true); if (active.ids) setSelected(active.ids); }
      else {
        const previousEdits = editsRef.current;
        move(event);
        if (active.ids && active.offset) {
          const moved = moveSelection(active.original, active.ids, active.offset.dx, active.offset.dy, area);
          update(moved.items); setSelected(moved.ids);
        }
        if (active.erasing) update(active.start.x === active.last.x && active.start.y === active.last.y ? active.original.filter(item => item.id !== active.clicked) : eraseRectangle(active.original, cellRectangle(active.start, active.last), editLayers, mirror, visual));
        if (active.drawing && tool === 'brush') paint(cellsBetween(active.start, active.last, true));
        if (active.drawing && tool === 'line') paint(cellsBetween(active.start, active.last));
        if (!sameDraft(current.current, active.original)) remember(previousEdits);
      }
    }
    gesture.current = null; setMovePreview(null); setPreviewCells([]); setRubberband(null); setPanning(false);
    if (canvas.current.hasPointerCapture(event.pointerId)) canvas.current.releasePointerCapture(event.pointerId);
  };
  const step = (forward) => {
    const history = forward ? redo : undo; if (locked) return;
    const index = history.findLastIndex(entry => (entry.scope ?? null) === (decalMode ? z : null));
    if (index < 0) return;
    const snapshot = history[index];
    const next = collaborativeDraft(baseline, data.peerDrafts || [], snapshot.edits || [], id => !!visuals.get(`entity:${id}`)?.exclusive || visuals.get(`entity:${id}`)?.category === 'wall');
    const previous = { edits: editsRef.current, expansion: { ...expansion }, scope: decalMode ? z : null };
    if (forward) { setUndo((h) => [...h, previous]); setRedo(history.filter((_, i) => i !== index)); }
    else { setRedo((h) => [...h, previous]); setUndo(history.filter((_, i) => i !== index)); }
    const scoped = decalMode ? scopeDecalChanges(current.current, next, z) : next;
    replaceEdits(decalMode ? trackLocalEdits(current.current, scoped, editsRef.current) : (snapshot.edits || []));
    update(scoped, true); if (!decalMode) setExpansion(snapshot.expansion); setSelected([]);
  };
  const remove = () => {
    const region = selectionRegion.current;
    const rectangle = region && region.ids.length === selected.length && region.ids.every(id => selectionIds.has(id)) ? region.rectangle : null;
    change(rectangle ? eraseRectangle(current.current, rectangle, editLayers, mirror, visual) : current.current.filter(i => !selectionIds.has(i.id)));
    setSelected([]); selectionRegion.current = null;
  };
  const reflect = (axis = 'x') => {
    if (!selected.length || locked) return;
    const region = selectionRegion.current;
    const rectangle = region && region.ids.length === selected.length && region.ids.every(id => selectionIds.has(id)) &&
      current.current.filter(item => selectionIds.has(item.id)).every(item => inside({x:Math.floor(item.x),y:Math.floor(item.y)},region.rectangle)) ? region.rectangle : null;
    const result = reflectSelection(current.current, selected, axis, id => !!visuals.get(`entity:${id}`)?.diagonal, rectangle);
    if (rectangle) selectionRegion.current = { rectangle, ids: result.ids };
    change(result.items, false); setSelected(result.ids);
  };
  const rotate = () => {
    if (selected.length && activeTool === 'select') change(current.current.map((i) => selectionIds.has(i.id) && i.kind !== 'tile' ? { ...i, rotation: (i.rotation + 90) % 360 } : i));
    else setRotation((r) => (r + 90) % 360);
  };
  useEffect(() => {
    if (!data.copyVersion || copying?.id !== data.copyVersion) return;
    clipboardRef.current = copyItems(data.copyItems || []); setClipboard(clipboardRef.current); setCopying(false);
  }, [data.copyVersion]);
  const copySelection = (items, systemClipboard = false) => {
    if (!items.length || copying) return;
    if (systemClipboard || data.copySupported && items.some(item => item.kind === 'entity' && item.id.startsWith('e:'))) {
      const id = startTransfer(items, 'copy', '', systemClipboard);
      if (id) setCopying({ token: data.token, id });
    } else { clipboardRef.current=copyItems(items);setClipboard(clipboardRef.current); }
  };
  const sendClipboardVisuals = () => {
    const queue = clipboardVisualQueue.current;
    if (!queue || queue.offset >= queue.entries.length) { clipboardVisualQueue.current = null; return; }
    queue.request = `${queue.id}:${queue.offset}`;
    act('clipboardVisuals', { request: queue.request, entries: queue.entries.slice(queue.offset, queue.offset + 12) });
    queue.offset += 12;
  };
  useEffect(() => {
    if (clipboardVisualQueue.current?.request === data.clipboardVisualAck) sendClipboardVisuals();
  }, [data.clipboardVisualAck]);
  const paste = (items = clipboardRef.current) => {
    if (editingLocked.current || gesture.current || copying) return;
    const copied = decalMode ? decalTemplate(items, z) : items;
    if (!copied.length) return;
    const origin = templateOrigin(copied);
    const location = lastPointer.current;
    const target = location && inside(location, area) ? cellOf(location) : hover || { x: origin.x + 1, y: origin.y + 1 };
    let outside = 0;
    const missing = new Map();
    const next = insertTemplate(current.current, copied, target, 0, nextId, item => {
      if (!inside(item, area)) { outside++; return false; }
      const key = `${item.kind}:${item.prototype}`;
      if (!visuals.has(key)) missing.set(key, { kind: item.kind, id: item.prototype });
      return true;
    });
    if (missing.size) {
      clipboardVisualQueue.current = { id: `${Date.now()}_${counter.current++}`, entries: [...missing.values()], offset: 0 };
      sendClipboardVisuals();
    }
    change(next); setSelected([]);
    if (outside) setFailure({ title: 'Часть объектов не вставлена', message: `За пределами области редактирования: ${outside}.` });
  };
  const pasteFromDevice = event => {
    if (event.target.closest('input,textarea,select,[contenteditable]:not([contenteditable=false])')) return;
    buildingPasteKey.current = false;
    const imageOnly = reference.imagePasteOnly.current;
    reference.imagePasteOnly.current = false;
    if (!active || locked || gesture.current || failure || contextMenu || confirmClose || copyMatches) {
      event.preventDefault();
      return;
    }
    if ((referenceOpen || imageOnly) && reference.handlePaste(event)) return;
    event.preventDefault();
    if (referenceOpen || imageOnly) {
      setFailure({ title: 'Не удалось вставить скриншот', message: 'В буфере обмена нет изображения.' });
      return;
    }
    try { paste(readGridClipboard(event.clipboardData?.getData('text/plain')) ?? undefined); }
    catch (error) { setFailure({ title: 'Не удалось прочитать фрагмент грида', message: error.message }); }
  };
  const menuItems = contextMenu ? contextMenu.ids.map(id => current.current.find(item => item.id === id)).filter(item => item && editable(item)) : [];
  const menuItem = contextMenu ? menuItems.find(item => item.id === contextMenu.item) : null;
  const menuTargets = menuItem ? selectionIds.has(menuItem.id) ? current.current.filter(item => selectionIds.has(item.id)) : [menuItem] : [];
  const menuAction = action => {
    if (locked || !contextMenu) return;
    const targets = menuTargets;
    if (action === 'select' && menuItem) { setSelected([menuItem.id]); setTool('select'); }
    if (action === 'copy' && targets.length) { copySelection(targets, true); setSelected(targets.map(item => item.id)); setTool('select'); }
    if (action === 'copyMatches' && menuItem) setCopyMatches(menuItem);
    if (action === 'duplicate') {
      const source = targets.length ? targets : clipboard;
      const copied = decalMode ? decalTemplate(source, z) : source;
      if (copied.length) {
        const target = { x: contextMenu.cell.x + (targets.length ? 1 : 0), y: contextMenu.cell.y };
        const template = makeTemplate(copied);
        if (projectTemplate(template, target).some(item => !inside(item, area))) setFailure({ title: 'Не удалось вставить постройку', message: 'Постройка выходит за границы плана. Выберите другое место для вставки.' });
        else change(insertTemplate(current.current, template, target, 0, nextId));
      }
    }
    if (action === 'rotate') { const ids = new Set(targets.map(item => item.id)); change(current.current.map(item => ids.has(item.id) && item.kind !== 'tile' ? { ...item, rotation: (item.rotation + 90) % 360 } : item)); }
    if (action === 'delete') { const ids = new Set(targets.map(item => item.id)); change(current.current.filter(item => !ids.has(item.id))); setSelected([]); }
    if (action === 'pick' && menuItem) {
      pickBrush(menuItem); setSelected([]);
    }
    setContextMenu(null);
  };
  const copyMatching = radius => {
    if (locked || copying) return;
    const origin = current.current.find(item => item.id === copyMatches?.id);
    setCopyMatches(null);
    if (!origin || origin.kind !== copyMatches.kind || origin.prototype !== copyMatches.prototype) {
      setFailure({ title: 'Не удалось скопировать однотипные', message: 'Исходный объект изменился. Выберите его заново.' });
      return;
    }
    copySelection(matchingItems(current.current, origin, radius, item => !decalMode || item.z === z), true);
  };
  useEffect(() => {
    if (!active) { stopKeyboardPan(); return; }
    const key = (event) => {
      if (event.ctrlKey && event.code === 'KeyS') { event.preventDefault(); downloadDraft(); return; }
      if (event.target?.closest('input:not([type=checkbox]),textarea,select,[contenteditable=true],[role=separator],[role=combobox]')) return;
      if (failure || contextMenu || confirmClose || copyMatches) {
        if (editorKey(event) === 'escape') { event.preventDefault(); if (failure) setFailure(null); else if (contextMenu) setContextMenu(null); else if (copyMatches) setCopyMatches(null); else setConfirmClose(false); }
        return;
      }
      const direction = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.code || event.key];
      if (direction && !event.ctrlKey && !event.altKey) {
        event.preventDefault();
        if (!gesture.current) {
          const pan = keyboardPan.current; pan.keys.add(event.code || event.key); pan.shift = !!event.shiftKey;
          if (pan.frame === null) { pan.time = performance.now(); pan.frame = requestAnimationFrame(panFrame); }
          setHover(null); setPointer(null);
        }
        return;
      }
      if (event.code === 'KeyD' && !event.ctrlKey && !event.altKey && !event.metaKey) {
        event.preventDefault();
        if (!event.repeat && !locked && !gesture.current) {
          if (tool==='route' && route.editing) route.removePoint();
          else if (selected.length) remove();
          else { deleteHold.current = true; setDeleteHeld(true); }
        }
        return;
      }
      if (event.code === 'KeyS' && !event.ctrlKey && !event.altKey && !event.metaKey) {
        event.preventDefault();
        if (!editingLocked.current && !gesture.current && !event.repeat) {
          selectHold.current = true; setSelectHeld(true); setTool('select');
          const location = lastPointer.current;
          selectShortcutItem.current = location && inside(location, area) ? underPointer(location)[0] : null;
        }
        return;
      }
      if (event.code === 'Space') { event.preventDefault(); space.current = true; setPanning(true); return; }
      if (editorKey(event) === 'shift') { keyboardPan.current.shift = true; shiftHeld.current = true; setShift(true); }
      if (locked || gesture.current) return;
      const key = editorKey(event);
      if (event.ctrlKey && key === 'z') { event.preventDefault(); if(tool==='route'&&(event.shiftKey?route.canRedo:route.canUndo))route.undo(event.shiftKey);else step(event.shiftKey); }
      else if (event.ctrlKey && key === 'y') { event.preventDefault(); if(tool==='route'&&route.canRedo)route.undo(true);else step(true); }
      else if (event.ctrlKey && key === 'c') {
        if (window.getSelection()?.toString()) return;
        event.preventDefault();
        if (!event.repeat) copySelection(current.current.filter(item => selectionIds.has(item.id)), true);
      }
      else if (event.ctrlKey && key === 'v' && !event.altKey && !event.shiftKey && !event.repeat) {
        if (!referenceOpen && !reference.imagePasteOnly.current) {
          if (event.nativeBridge) paste();
          else buildingPasteKey.current = true;
        }
      }
      else if ((event.code==='Enter'||key==='enter')&&tool==='route'&&route.editing) {event.preventDefault();route.finish();}
      else if (key === 'delete') { event.preventDefault(); remove(); }
      else if (key === 'm' && !event.ctrlKey && !event.altKey && !event.metaKey) { event.preventDefault(); if (!event.repeat) reflect(event.shiftKey ? 'y' : 'x'); }
      else if (key === 'r') { event.preventDefault(); rotate(); }
      else if (key === 'escape') {
        if (decalMode && !selected.length) setDecalEditing(false);
        route.reset(); setContextMenu(null); setSelected([]); setTool('select'); setBrush(null); setTemplateBrush(null);
      }
      else if (!event.ctrlKey && !event.altKey) {
        const shortcuts = { 1: 'pan', 2: 'brush', 3: 'line', ...(!decalMode && { 4: 'route' }), e: 'pick' };
        if (shortcuts[key]) { event.preventDefault(); setTool(shortcuts[key]); }
      }
    };
    const release = event => {
      if (event.code === 'KeyV' && buildingPasteKey.current) {
        buildingPasteKey.current = false;
        // CEF may omit the paste event on an empty system clipboard.
        if (!referenceOpen) paste();
      }
      if (event.code === 'KeyS') {
        const item = selectShortcutItem.current;
        selectShortcutItem.current = null;
        selectHold.current = false; setSelectHeld(false);
        // A tap copies the hovered object. Dragging must not start a copy transfer.
        if (item && !gesture.current && !editingLocked.current) {
          setSelected([item.id]); selectionRegion.current = null; copySelection([item]);
        }
      }
      if (event.code === 'KeyD') { deleteHold.current = false; setDeleteHeld(false); }
      keyboardPan.current.keys.delete(event.code || event.key);
      if (!keyboardPan.current.keys.size) stopKeyboardPan();
      if (event.code === 'Space') { space.current = false; setPanning(false); }
      if (editorKey(event) === 'shift') { keyboardPan.current.shift = false; shiftHeld.current = false; setShift(false); }
    };
    const blur = () => { buildingPasteKey.current = false; selectShortcutItem.current = null; selectHold.current = false; setSelectHeld(false); deleteHold.current = false; setDeleteHeld(false); stopKeyboardPan(); keyboardPan.current.shift = false; space.current = false; shiftHeld.current = false; setPanning(false); setShift(false); };
    const nativeKey = event => { const input = { ...event.detail, nativeBridge: true, target: document.activeElement, preventDefault() {} }; if (input.down) key(input); else release(input); };
    document.addEventListener('keydown', key, true); document.addEventListener('keyup', release, true); window.addEventListener('blur', blur); window.addEventListener('grid-editor-key', nativeKey);
    return () => { document.removeEventListener('keydown', key, true); document.removeEventListener('keyup', release, true); window.removeEventListener('blur', blur); window.removeEventListener('grid-editor-key', nativeKey); };
  }, [active, draft, selected, locked, tool, selectHeld, undo, redo, hover, clipboard, failure, contextMenu, confirmClose, copyMatches, referenceOpen, mirror, area, zoom, layers,
    exporting, data.downloading, data.gridName, data.alwaysPowered, data.forceGravity, data.safeAtmosphere, data.apartmentProtected, decalMode, z, editLayers, expansion, data.gridX, data.gridY, data.gridWidth, data.gridHeight, pointer, route.graph, route.canUndo, route.canRedo, visuals, copying]);
  useEffect(() => {
    if (active) return;
    buildingPasteKey.current = false;
    stopKeyboardPan(); keyboardPan.current.shift = false;
    selectShortcutItem.current = null;
    space.current = shiftHeld.current = selectHold.current = deleteHold.current = false;
    setPanning(false); setShift(false); setSelectHeld(false); setDeleteHeld(false);
    gesture.current = null; setMovePreview(null); setRubberband(null); setPreviewCells([]); setContextMenu(null);
  }, [active]);
  const restoreZoomCenter = () => {
    const center = zoomCenter.current; if (!center) return;
    const node = viewport.current;
    // Half a viewport of padding lets even the plan's edges stay at the camera center.
    node.scrollLeft = center.x * cellSize;
    node.scrollTop = center.y * cellSize;
    // Keep the precise anchor across wheel events: integer scroll rounding at a
    // tiny scale must not accumulate into a large jump when zooming back in.
    settledCamera.current = { center, left: node.scrollLeft, top: node.scrollTop, width: node.clientWidth, height: node.clientHeight };
    zoomCenter.current = null;
  };
  const setScale = (value, center) => {
    const node = viewport.current, bounds = node.getBoundingClientRect(), plan = canvas.current.getBoundingClientRect();
    const saved = settledCamera.current;
    const unchanged = saved && saved.left === node.scrollLeft && saved.top === node.scrollTop && saved.width === node.clientWidth && saved.height === node.clientHeight;
    // Capture the camera before the browser clamps scroll offsets to the smaller plan.
    zoomCenter.current = center || zoomCenter.current || (unchanged ? saved.center : null) || {
      x: (bounds.left + node.clientWidth / 2 - plan.left) / cellSize,
      y: (bounds.top + node.clientHeight / 2 - plan.top) / cellSize,
    };
    const next = Math.max(0.001, Math.min(4, value));
    requestedZoom.current = next;
    if (next === zoom) {
      restoreZoomCenter(); measureView();
    }
    setZoom(next); setHover(null); setPointer(null);
  };
  useLayoutEffect(() => {
    restoreZoomCenter();
    measureView();
  }, [zoom, view.width, view.height]);
  const fit = () => {
    if (!viewport.current || !canvas.current) return;
    // Keep resize handles clear of the brush and zoom controls at the corners.
    const inset = Math.min(viewport.current.clientHeight / 4, 56 * uiScale.percent / 100);
    setScale(Math.min((viewport.current.clientWidth - 32) / (area.width * 32), (viewport.current.clientHeight - 2 * inset) / (area.height * 32)),
      { x: area.width / 2, y: area.height / 2 });
  };
  const fitted = useRef(false);
  useEffect(() => {
    if (!active) return;
    const frame = requestAnimationFrame(() => {
      if (fitted.current) { measureView(); return; }
      const camera = data.camera;
      if (camera && [camera.zoom, camera.x, camera.y].every(Number.isFinite) && camera.zoom > 0) {
        setScale(camera.zoom, {
          x: Math.max(0, Math.min(area.width, camera.x - area.x)),
          y: Math.max(0, Math.min(area.height, area.y + area.height - camera.y)),
        });
      } else fit();
      fitted.current = true;
    });
    return () => cancelAnimationFrame(frame);
  }, [active, area, data.camera]);
  // Checkpoint the grid-space center, not viewport pixels. Keep one trailing
  // update during continuous pan/zoom, including when switching to another tab.
  const cameraSave = useRef({ timer: null, pending: null });
  const flushCamera = useCallback(() => {
    const save = cameraSave.current;
    clearTimeout(save.timer); save.timer = null;
    if (save.pending) sendAct('camera', save.pending);
    save.pending = null;
  }, [sendAct]);
  useEffect(() => {
    if (!active) { flushCamera(); return; }
    const node = viewport.current;
    if (!fitted.current || !node?.clientWidth || !node.clientHeight || zoomCenter.current) return;
    const saved = settledCamera.current;
    const center = saved && saved.left === node.scrollLeft && saved.top === node.scrollTop
      ? saved.center : { x: node.scrollLeft / cellSize, y: node.scrollTop / cellSize };
    const save = cameraSave.current;
    save.pending = { zoom, x: area.x + center.x, y: area.y + area.height - center.y };
    if (save.timer === null) save.timer = setTimeout(flushCamera, 120);
  }, [active, zoom, view, area.x, area.y, area.height, flushCamera]);
  useEffect(() => () => clearTimeout(cameraSave.current.timer), []);
  const wheel = (event) => {
    event.preventDefault();
    if (gesture.current) return;
    setScale(requestedZoom.current * (event.deltaY < 0 ? 1.15 : 1 / 1.15));
  };
  useEffect(() => {
    const view = viewport.current;
    view.addEventListener('wheel', wheel, { passive: false });
    return () => view.removeEventListener('wheel', wheel);
  }, [zoom]);
  const pointedItems = useMemo(() => pointer ? underPointer(pointer) : [], [pointer, spatialIndex, editLayers, visuals]);
  const hoveredItem = !gesture.current?.selecting && (shift || ['pick', 'select'].includes(activeTool)) ? pointedItems[0] : null;
  const selectedItems = useMemo(() => selectionIds.size
    ? displayed.filter(item => selectionIds.has(item.id) && visibleItem(item, sceneLayers, visual(item))) : [],
  [displayed, selectionIds, sceneLayers, visuals]);
  const highlightedItems=useMemo(()=>!movePreview&&hoveredItem&&!selectionIds.has(hoveredItem.id)?[...selectedItems,hoveredItem]:selectedItems,[selectedItems,hoveredItem,selectionIds,movePreview]);
  const one = selectedItems[0];
  const patchSelected = (patch) => change(current.current.map((i) => selectionIds.has(i.id) && i.kind !== 'tile' ? { ...i, ...patch } : i));
  const favorite = (kind, id) => (data.favorites || []).some((f) => f.kind === kind && f.id === id);
  const chooseBrush = entry => {
    setDecalEditing(entry.kind === 'decal');
    setBrush(entry); setTemplateBrush(null); setTool('brush'); setSelected([]); setCatalogOpen(false);
    if (entry.kind === 'decal') setActivePanel('layers');
  };
  const hotbarAt = event => {
    const slot = document.elementFromPoint(event.clientX, event.clientY)?.closest('[data-hotbar-slot]');
    return slot ? Number(slot.dataset.hotbarSlot) : null;
  };
  const startBrushDrag = (event, entry) => {
    if (locked || event.button !== 0) return;
    catalogDrag.current = { entry, x: event.clientX, y: event.clientY, pointer: event.pointerId, source: event.currentTarget, moved: false };
    event.currentTarget.setPointerCapture(event.pointerId);
  };
  const moveBrushDrag = event => {
    const drag = catalogDrag.current;
    if (!drag || drag.pointer !== event.pointerId) return;
    if (!drag.moved && Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 5) return;
    event.preventDefault(); event.stopPropagation(); drag.moved = true;
    setDraggedBrush({ entry: drag.entry, x: event.clientX, y: event.clientY }); setHotbarDrop(hotbarAt(event));
  };
  const endBrushDrag = (event, cancelled = false) => {
    const drag = catalogDrag.current;
    if (!drag || drag.pointer !== event.pointerId) return;
    catalogDrag.current = null; setDraggedBrush(null); setHotbarDrop(null);
    if (drag.source.hasPointerCapture(event.pointerId)) drag.source.releasePointerCapture(event.pointerId);
    if (!drag.moved) return;
    event.preventDefault(); event.stopPropagation(); suppressCatalogClick.current = true;
    setTimeout(() => { suppressCatalogClick.current = false; }, 0);
    const slot = hotbarAt(event);
    if (!cancelled && !locked && slot !== null) act('hotbarSet', { slot, kind: drag.entry.kind, id: drag.entry.id });
  };
  const templatePreview = templateBrush && hover && activeTool === 'brush' ? projectTemplate(templateBrush.items, hover, rotation / 90) : [];
  const close = () => changes || route.editing ? setConfirmClose(true) : act('close');
  useEffect(() => { if (closeRequest && !pending && !exporting && !data.downloading) close(); }, [closeRequest]);
  useEffect(() => { if (data.closeRequested) close(); }, [data.closeRequested]);
  const setMirroring = enabled => { mirrorPairs.current.clear(); setMirror({ ...mirror, enabled }); };
  const sectionButton = id => <button className="GridEditor__fold" aria-expanded={activePanel === id}
    onClick={() => showPanel(activePanel === id ? 'properties' : id)}>
    <GridIcon name={activePanel === id ? 'down' : 'right'} />{panelNames[id]}
  </button>;
  const resetDraft = () => {
    remember();
    const next = decalMode ? scopeDecalChanges(current.current, baseline, z) : baseline;
    replaceEdits(decalMode ? trackLocalEdits(current.current, next, editsRef.current) : []);
    update(next, true); setSelected([]);
    if (!decalMode) setExpansion({ left: 0, right: 0, bottom: 0, top: 0 });
  };
  return <div ref={root} hidden={!active} className="GridEditor" style={{
    '--catalog-width': `${panelWidths.left}px`, '--properties-width': `${panelWidths.right}px`,
    '--ui-scale': uiScale.percent / 100,
  }} onPointerDownCapture={() => act('focus')}
    onPointerMoveCapture={moveBrushDrag} onPointerUpCapture={event => endBrushDrag(event)} onPointerCancelCapture={event => endBrushDrag(event, true)}
    onClickCapture={event => { if (suppressCatalogClick.current) { event.preventDefault(); event.stopPropagation(); suppressCatalogClick.current = false; } }}
    onPasteCapture={pasteFromDevice}
    onDragOver={event => { if (event.dataTransfer.types.includes('Files')) event.preventDefault(); }}
    onDrop={event => { if (event.dataTransfer.files.length) { event.preventDefault(); reference.importFile(event.dataTransfer.files[0]); } }}
    onFocusCapture={e => act('editing', { canvas: e.target === canvas.current, active: !!e.target.closest('input:not([type=checkbox]),textarea,select,[contenteditable=true],[role=slider]') })}
    onBlurCapture={e => act('editing', { active: !!e.relatedTarget?.closest('input:not([type=checkbox]),textarea,select,[contenteditable=true],[role=slider]') })}>
    {tabBar}
    <header>
      <div className="GridEditor__brand"><GridIcon name="layers" /><span>GridEditor</span></div>
      <div className="GridEditor__identity"><strong>
        {tabBar ? <span className="GridEditor__gridName" title={data.gridName}>{data.gridName || `Grid #${data.grid}`}</span> :
          <span role="tablist" aria-label="Открытые гриды">
            <button role="tab" aria-selected="true" title={data.sourcePath || `Grid #${data.grid}`} onClick={() => act('focus')}>
              <span className="GridEditor__gridName">{data.gridName || `Grid #${data.grid}`}</span>
            </button>
          </span>}
        <small>{data.gridName && `#${data.grid} · `}{area.width}×{area.height}</small></strong>
        {data.sourcePath && <code className="GridEditor__sourcePath" title={data.sourcePath}>{data.sourcePath}</code>}
      </div>
      <span className={`GridEditor__draftStatus ${changes ? 'dirty' : ''}`} role="status">
        {pending ? 'Применение…' : before ? 'Исходный грид' : changes ? `${changes} ${changesLabel(changes)}` : 'Без изменений'}
      </span>
      <div className="GridEditor__history">
        <button aria-label="Отменить · Ctrl+Z" title="Отменить · Ctrl+Z" disabled={!undo.length || locked} onClick={() => step(false)}><GridIcon name="undo" /></button>
        <button aria-label="Повторить · Ctrl+Shift+Z" title="Повторить · Ctrl+Shift+Z" disabled={!redo.length || locked} onClick={() => step(true)}><GridIcon name="redo" /></button>
        <button disabled={pending} className={before ? 'active' : ''} aria-pressed={before} onClick={() => setBefore(!before)} aria-label="До / После" title="До / После"><GridIcon name="compare" /><span>До / После</span></button>
      </div>
      <EditorMenus scale={uiScale} active={active} />
      <button aria-label="Закрыть" title="Закрыть грид" onClick={close} disabled={pending}><GridIcon name="close" /></button>
    </header>
    <div className="GridEditor__body">
      <nav className="GridEditor__toolRail" aria-label="Инструменты">{[['select', 'Выделение · S'], ...tools].filter(([id]) => !decalMode || id !== 'route').map(([id, name]) =>
        <button key={id} aria-label={name} title={name} aria-pressed={activeTool === id} disabled={locked || !!templateBrush && id === 'line'}
          className={activeTool === id ? 'active' : ''} onClick={() => { setTool(id); if (id === 'route') showPanel('networks'); }}><GridIcon name={id === 'route' ? 'networks' : id} /><small>{id === 'select' ? 'S' : name.split(' · ')[1]}</small></button>)}
        <button aria-label="Повернуть · R" title="Повернуть · R" disabled={locked} onClick={rotate}><GridIcon name="rotate" /><small>R</small></button>
      </nav>
      <aside id={`grid-editor-catalog-${data.token}`} className="GridEditor__catalog" hidden={!catalogOpen} aria-label="Каталог прототипов">
        <div className="GridEditor__panelHeading"><strong>Каталог</strong><button aria-label="Закрыть каталог" onClick={() => setCatalogOpen(false)}>×</button></div>
        <nav>{categories.map(([id, name]) => <button key={id} className={category === id ? 'active' : ''} onClick={() => setCategory(id)}>{name}</button>)}</nav>
        <input aria-label="Поиск прототипов" maxLength={100} placeholder="Название или ID прототипа…" value={query} onFocus={() => act('focus')} onChange={(e) => setQuery(e.target.value)} />
        {category === 'templates' && <div className="GridEditor__saveTemplate">
          <strong>Свой шаблон</strong><input aria-label="Имя шаблона" value={templateName} maxLength={64} onFocus={() => act('focus')} onChange={(e) => setTemplateName(e.target.value)} />
          <button disabled={locked || !selected.length || selected.length > 512 || !templateName.trim()} onClick={() =>
            startTransfer(makeTemplate(draft.filter((i) => selectionIds.has(i.id))), 'template', templateName.trim())}>Сохранить выделение</button>
        </div>}
        <div ref={catalogView} className="GridEditor__entries" onScroll={event => {
          catalogScrolledAt.current = performance.now();
          setCatalogScroll(event.currentTarget.scrollTop);
        }}>
          {category === 'templates' ? (data.templates || [])
            .filter(entry => entry.name.toLowerCase().includes(query.toLowerCase()))
            .map(entry => <div key={entry.id} className="GridEditor__entry">
              <button disabled={locked} className={templateBrush?.id === entry.id ? 'active' : ''} onClick={() => {
                setTemplateBrush(entry); setBrush(null); setTool('brush'); setSelected([]); setRotation(0); setCatalogOpen(false);
              }}><span>{entry.name}<small>{entry.items.length} элементов</small></span></button>
              <button aria-label={`Удалить шаблон ${entry.name}`} disabled={locked}
                onClick={() => setConfirmClose({ deleteTemplate: entry.id, name: entry.name })}>×</button>
            </div>) : <div style={{ height: Math.ceil(catalogCount / columns) * rowHeight, position: 'relative' }}>
            {Array.from({ length: active && catalogOpen ? Math.max(0, catalogEnd - catalogStart) : 0 }, (_, offset) => {
              const index = catalogStart + offset;
              const entry = catalogRows[index];
              const style = {
                top: Math.floor(index / columns) * rowHeight, height: rowHeight,
                left: `${index % columns * 100 / columns}%`, width: `${100 / columns}%`,
              };
              if (!entry) return <div key={index} style={style} className="GridEditor__prototype">Загрузка…</div>;
              const starred = favorite(entry.kind, entry.id);
              return <div key={`${entry.kind}:${entry.id}`} style={style} className="GridEditor__prototype">
                <button disabled={locked} title={entry.id} draggable={false} onPointerDown={event => startBrushDrag(event, entry)}
                  className={brush?.id === entry.id && brush?.kind === entry.kind ? 'active' : ''} onClick={() => chooseBrush(entry)}>
                  <span className="GridEditor__sprite"><Sprite images={entry.images} color={entry.kind === 'decal' ? color : undefined} /></span>
                  <span title={entry.name}>{entry.name}</span>
                  <small>{entry.id}</small>
                </button>
                <button aria-label={`${starred ? 'Убрать из' : 'Добавить в'} избранное ${entry.name}`} aria-pressed={starred}
                  disabled={locked} onClick={() => act('favorite', { kind: entry.kind, id: entry.id })}>{starred ? '★' : '☆'}</button>
              </div>;
            })}
          </div>}
        </div>
        {category !== 'templates' && <div className="GridEditor__pages">{catalogCount ? `Найдено: ${catalogCount}` : 'Нет результатов'}</div>}
      </aside>
      {catalogOpen && divider('left')}
      <main>
        <div className="GridEditor__brushBar">
          <button className="GridEditor__currentBrush" onClick={() => catalogOpen ? setCatalogOpen(false) : openCatalog()} title={brush?.id || templateBrush?.name || 'Открыть каталог'}>
            {brush && <span className="GridEditor__sprite"><Sprite images={brush.images} color={brush.kind === 'decal' ? color : undefined} /></span>}
            <span>{templateBrush?.name || brush?.name || brush?.id || 'Выбрать кисть'}</span>
            <GridIcon name="down" />
          </button>
          {decalMode && activePanel !== 'layers' && <button aria-label="Выйти из режима декалирования" disabled={locked}
            onClick={() => setDecalEditing(false)}>Декали <GridIcon name="close" /></button>}
        </div>
        <div className="GridEditor__zoom">
          <button aria-label="Уменьшить масштаб" onClick={() => setScale(requestedZoom.current / 1.15)}>−</button>
          <span>{Math.round(zoom * 100)}%</span>
          <button aria-label="Увеличить масштаб" onClick={() => setScale(requestedZoom.current * 1.15)}>+</button>
          <button aria-label="Вписать" title="Вписать грид" onClick={fit}><GridIcon name="fit" /></button>
        </div>
        {sceneProgress && (showProgress || sceneProgress.error) && <div className={`GridEditor__loading ${sceneProgress.blocking ? 'blocking' : ''}`} role="status">
          <div>{sceneProgress.error ? <><strong>Не удалось подготовить карту</strong><span>{sceneProgress.error}</span>
            <button onClick={() => setSceneAttempt(value => value + 1)}>Повторить</button></> : <>
            <span>{sceneProgress.label} · {Math.round(100 * sceneProgress.done / Math.max(1, sceneProgress.total))}%</span>
            <progress aria-label={sceneProgress.label} value={sceneProgress.done} max={Math.max(1, sceneProgress.total)} />
          </>}</div>
        </div>}
        {/* CSS sizes the pan margins in the same layout pass as the inspector, before the browser clamps scroll offsets. */}
        <div ref={viewport} className="GridEditor__viewport" onScroll={measureView} onContextMenu={(e) => e.preventDefault()}>
          <div className="GridEditor__surface" style={{ width: `calc(100% + ${area.width * cellSize}px)`, height: `calc(100% + ${area.height * cellSize}px)` }}
            onPointerDown={down} onPointerMove={move} onPointerUp={(e) => up(e)} onPointerCancel={(e) => up(e, true)} onPointerLeave={() => { if (!gesture.current) {setHover(null);setPointer(null);lastPointer.current=null;} }}>
          <div ref={canvas} className={`GridEditor__canvas ${gridLines ? 'grid' : ''} ${panning ? 'panning' : ''} tool-${deleteHeld ? 'erase' : activeTool}`} tabIndex={0} aria-label="План grid"
            style={{ left: `calc(50% - ${area.width * cellSize / 2}px)`, top: `calc(50% - ${area.height * cellSize / 2}px)`,
              width: area.width * cellSize, height: area.height * cellSize, '--cell': `${cellSize}px` }}>
            {!decalMode && !before && [['left'], ['right'], ['top'], ['bottom'], ['left', 'top'], ['right', 'top'], ['left', 'bottom'], ['right', 'bottom']].map(sides =>
              <button key={sides.join('-')} aria-label={`Растянуть grid: ${sides.join(' ')}`} disabled={locked}
                className={`GridEditor__resizeGrid ${sides.join(' ')}`} onPointerDown={event => startGridResize(sides, event)}
                onPointerMove={moveGridResize} onPointerUp={event => endGridResize(event)} onPointerCancel={event => endGridResize(event, true)} />)}
            <GridEditorScene key={`${data.token}:${sceneAttempt}`} token={data.token} pool={scenePool} active={active} index={spatialIndex} area={area} layers={sceneLayers} visuals={visuals} view={view} cellSize={cellSize} onProgress={setSceneProgress} />
            {active && !before && !!peerDrafts.peers.length && <GridEditorPeers items={[]} removed={peerDrafts.removed} area={area} view={view} cellSize={cellSize} visuals={visuals} layers={sceneLayers} />}
            {active && atmosMode && data.atmosToken === data.token && !before && <GridEditorAtmos cells={atmosCells} area={area} view={view} cellSize={cellSize} />}
            {mirror.enabled && <div className={`GridEditor__mirrorLine ${mirror.axis}`} style={mirror.axis === 'x' ? { left: (mirror.center - area.x) * cellSize, height: area.height * cellSize } : { top: (area.y + area.height - mirror.center) * cellSize, width: area.width * cellSize }} />}
            {reference.overlay}
            {rubberband && <div className={`GridEditor__rubberband ${(deleteHeld || gesture.current?.erasing) ? 'erase' : ''}`} style={{
              left: (rubberband.x - area.x) * cellSize, top: (area.y + area.height - rubberband.y - rubberband.height) * cellSize,
              width: rubberband.width * cellSize, height: rubberband.height * cellSize }} />}
             {route.visible && <GridEditorNetworks items={displayed} layers={sceneLayers} area={area} view={view} cellSize={cellSize}/>}
             {!decalMode && !before && tool==='route' && layers[route.profile.kind] && <GridEditorRouteHandles route={route} area={area} view={view} cellSize={cellSize} locked={locked}/>}
            <GridEditorSelection active={active} items={highlightedItems} visuals={visuals} area={area} layers={layers} view={view} cellSize={cellSize} offset={movePreview} />
            {active && !before && <GridEditorIssues issues={issues} area={area} view={view} cellSize={cellSize} />}
            {((deleteHeld || gesture.current?.erasing || ['brush','line'].includes(activeTool)) ? (previewCells.length ? previewCells : hover ? [hover] : []) : []).map((cell) => <div key={`${cell.x}:${cell.y}`} className={`GridEditor__cursor ${(deleteHeld || gesture.current?.erasing) ? 'erase' : ''}`}
              style={{ left: (cell.x - area.x) * cellSize, top: (area.y + area.height - 1 - cell.y) * cellSize, width: cellSize, height: cellSize }}>
              {brush && ['brush', 'line'].includes(activeTool) && <MapPreviewSprite item={{ kind: brush.kind, rotation, pipeLayer: brush.pipeLayer }} visual={brush} cellSize={cellSize} color={color} />}</div>)}
            {templatePreview.map((item, index) => <div key={`template_${index}`} className="GridEditor__cursor"
              style={{ left: (item.x - (item.kind === 'entity' ? .5 : 0) - area.x) * cellSize,
                top: (area.y + area.height - 1 - item.y + (item.kind === 'entity' ? .5 : 0)) * cellSize, width: cellSize, height: cellSize }}>
              <MapPreviewSprite item={item} visual={visual(item)} cellSize={cellSize} color={item.color} /></div>)}
          </div>
          </div>
        </div>
      </main>
      {activePanel && divider('right')}
      <aside ref={panel} id={`grid-editor-properties-${data.token}`} className="GridEditor__properties" hidden={!activePanel} aria-label="Панель настроек">
        <div className="GridEditor__panelHeading">
          <strong><GridIcon name={panelGroup || 'layers'} />{panelNames[panelGroup]}</strong>
          <button aria-label="Закрыть панель" onClick={() => setActivePanel(null)}><GridIcon name="close" /></button>
        </div>
        <section className="GridEditor__panelSection GridEditor__issuesList" hidden={activePanel !== 'issues'}>
          <strong>Ошибки: {issues.length}</strong>
          {!!exportIssues.length && <small>Ошибка последнего экспорта. После исправления повторите сохранение.</small>}
          {issues.map((issue, index) => <button key={index} onClick={() => showIssue(issue)}>
            <strong>⚠ {issue.name || issue.prototype || issue.id}</strong>
            {issue.prototype && <span>{issue.prototype}</span>}
            <span>{issue.id}{issue.located ? ` · (${Math.floor(issue.x)}, ${Math.floor(issue.y)})` : ' · вне текущего grid или без координат'}</span>
            {issue.component && <span>Компонент: {issue.component}</span>}
            <span>{issue.message}</span>
          </button>)}
        </section>
        {panelGroup === 'layers' && activePanel !== 'layers' &&
          <button className="GridEditor__back" onClick={() => showPanel('layers')}><GridIcon name="left" />Все слои</button>}
        {activePanel === 'layers' && !decalMode &&
          <LayerVisibility entries={visibilityLayers} layers={layers} setLayers={setLayers} />}
        <section className="GridEditor__panelSection GridEditor__modes" hidden={activePanel !== 'layers'}>
          {!decalMode && <>
            <strong>Режимы работы</strong>
            <button onClick={() => showPanel('networks')}><GridIcon name="networks" />Сети<GridIcon name="right" /></button>
          </>}
          <button className={atmosMode ? 'active' : ''} onClick={() => showPanel('atmos')}><GridIcon name="gas" />Атмосфера<GridIcon name="right" /></button>
          <button aria-pressed={decalMode} aria-label={decalMode ? 'Выйти из режима декалирования' : 'Режим декалирования'}
            disabled={locked} onClick={() => setDecalEditing(!decalMode)}>
            <GridIcon name="brush" />{decalMode ? 'Выйти из декалирования' : 'Декали'}<GridIcon name={decalMode ? 'close' : 'right'} />
          </button>
        {decalMode && <section className="GridEditor__decalLayers" aria-label="Слои декалей">
          <strong>Режим декалирования</strong>
          {decalLayers.map(layer => <button key={layer} className={z === layer ? 'active' : ''} disabled={locked} onClick={() => chooseLayer(layer)}>
            Слой {layer} · {decalCounts.get(layer) || 0}</button>)}
          <button disabled={locked || decalLayers.length >= 201} onClick={() => {
            const value = Array.from({ length: 201 }, (_, i) => i <= 100 ? i : 100 - i).find(value => !decalLayers.includes(value));
            if (value !== undefined) { setEmptyDecalLayers(values => [...values, value]); chooseLayer(value); }
          }}>Добавить слой декалей</button>
          <button disabled={locked} onClick={() => { const items = current.current.filter(editable); setSelected(items.map(item => item.id)); if (items.length === 1) { setColor(items[0].color); setRotation(items[0].rotation); setCleanable(items[0].cleanable); } setTool('select'); selectionRegion.current = null; }}>Выделить слой</button>
          <button disabled={locked} onClick={() => { change(current.current.filter(item => !editable(item))); setSelected([]); selectionRegion.current = null; }}>Удалить слой</button>
        </section>}
        {(decalMode || brush?.kind === 'decal' || one?.kind === 'decal') && <>
          <ColorSquare label="Цвет декали" value={color.slice(0, 7)} disabled={locked} onChange={rgb => {
            const value = rgb + (color.slice(7) || 'ff');
            if (value === color) return;
            setColor(value);
            if (one?.kind === 'decal') patchSelected({ color: value });
          }} />
          <label>Непрозрачность <input aria-label="Непрозрачность декали" type="range" min="0" max="255" value={parseInt(color.slice(7) || 'ff', 16)} disabled={locked} onChange={e => {
            const value = color.slice(0, 7) + Number(e.target.value).toString(16).padStart(2, '0'); setColor(value);
            if (one?.kind === 'decal') patchSelected({ color: value });
          }} /></label>
          <label>Слой декали <input aria-label="Слой декали" type="number" min={-100} max={100} value={z} disabled={locked} onChange={(e) => { const value = Math.max(-100, Math.min(100, Number(e.target.value))); if (decalMode) chooseLayer(value); else { setZ(value); if (one?.kind === 'decal') patchSelected({ z: value }); } }} /></label>
          <label><input type="checkbox" checked={cleanable} disabled={locked} onChange={(e) => { setCleanable(e.target.checked); if (one?.kind === 'decal') patchSelected({ cleanable: e.target.checked }); }} />Можно смыть</label>
        </>}
        </section>
        <section className="GridEditor__panelSection" data-panel="networks" hidden={activePanel !== 'networks'}>
        {!decalMode && <><strong>Провода и трубы</strong>{route.controls}</>}
        {!decalMode&&tool!=='route'&&<button disabled={locked} onClick={()=>setTool('route')}>Редактировать трассы</button>}
        </section>
        <section className="GridEditor__panelSection" data-panel="atmos" hidden={activePanel !== 'atmos'}>
        <strong>Атмосфера</strong>
        <label><input type="checkbox" checked={atmosMode} onChange={event => setAtmosMode(event.target.checked)} />Диагностика утечек</label>
        {atmosMode && <>
          {!atmosCurrent && data.atmosToken===data.token && <span>Результат предыдущей проверки</span>}
          <>
            <span>Герметичных клеток: {data.atmosSealed || 0}. С утечкой: {data.atmosLeaking || 0}. Выходов: {atmosLeaks.length}.</span>
            <button disabled={atmosBusy || locked || !!changes} onClick={() => requestAtmos()}>{atmosBusy ? 'Проверка…' : 'Проверить герметичность'}</button>
            <button disabled={atmosBusy || locked || !!changes} onClick={() => requestAtmos(true)}>Заполнить герметичные области</button>
            <span>Воздух: 101,3 кПа · 20 °C</span>
            {atmosFillRequested && <small>Заполнено клеток: {data.atmosFilled || 0}</small>}
            {atmosLeaks.slice(0, 8).map(cell => <button key={`${cell.x}:${cell.y}`} onClick={() => {
              viewport.current.scrollLeft = (cell.x + .5 - area.x) * cellSize;
              viewport.current.scrollTop = (area.y + area.height - cell.y - .5) * cellSize;
            }}>Выход наружу: {cell.x}, {cell.y}</button>)}
          </>
          {hoverAtmos && <small>Клетка {hoverAtmos.x}, {hoverAtmos.y}: {{ sealed: 'герметично', leaking: 'есть выход наружу', blocked: 'воздух заблокирован', space: 'космический тайл' }[hoverAtmos.status]}, {hoverAtmos.pressure.toFixed(1)} кПа.</small>}
        </>}

        </section>
        {panelGroup === 'layers' && (activePanel !== 'layers' || decalMode) &&
          <LayerVisibility compact entries={visibilityLayers} layers={layers} setLayers={setLayers} />}
        <div hidden={panelGroup !== 'properties'}>
        <section className="GridEditor__panelSection" hidden={activePanel !== 'properties' || !pointedItems.length}>
        {!!pointedItems.length && <><strong>Под курсором</strong>{pointedItems.slice(0, 8).map(item => <button key={item.id} disabled={locked} onPointerDown={e => e.preventDefault()} onClick={() => {
          if (tool === 'pick') pickBrush(item);
          else { setSelected([item.id]); setTool('select'); }
        }}>{visual(item)?.name || item.prototype}</button>)}</>}
        </section>
        <section className="GridEditor__panelSection" data-panel="properties" hidden={activePanel !== 'properties'}>
        <strong>{selected.length ? `Выбрано: ${selected.length}` : 'Кисть'}</strong><p>{one?.prototype || templateBrush?.name || brush?.name || 'Ничего не выбрано'}</p>
        <button disabled={locked} onClick={rotate}>Повернуть · R ({activeTool === 'select' && one ? one.rotation : rotation}°)</button>

        {one?.kind === 'entity' && <label><input type="checkbox" disabled={locked} checked={one.anchored} onChange={(e) => patchSelected({ anchored: e.target.checked })} />Закреплён</label>}
        {one && one.kind !== 'tile' && selected.length === 1 && ['x', 'y'].map((axis) => <label key={axis}>{axis.toUpperCase()}
          <input type="number" aria-label={`Координата ${axis.toUpperCase()}`} step={0.125} value={one[axis]} disabled={locked}
            onChange={(e) => { const value = Number(e.target.value); if (Number.isFinite(value)) patchSelected({ [axis]: value }); }} /></label>)}
        <button disabled={locked || !selected.length} onClick={() => reflect()}>Отразить · M</button>
        <button disabled={locked || !selected.length} onClick={remove}>Удалить · D / Delete</button>
        <button disabled={locked || !selected.length} onClick={() => copySelection(draft.filter(item => selectionIds.has(item.id)), true)}>Копировать · Ctrl+C</button>
        <button disabled={locked || copying || !clipboard.length} onClick={() => paste()}>{copying ? 'Копирование компонентов…' : 'Вставить · Ctrl+V'}</button>
        </section>
        {sectionButton('grid')}
        <section className="GridEditor__panelSection" data-panel="grid" hidden={activePanel !== 'grid'}>
        <label htmlFor={`grid-editor-name-${data.token}`}>Название грида</label>
        <input id={`grid-editor-name-${data.token}`} aria-label="Название грида" value={gridName} maxLength={data.gridNameMaxLength || 128}
          disabled={pending || gridNameSaving} onChange={event => setGridNameDraft(event.target.value)}
          onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); saveGridName(); } }} />
        <button disabled={pending || gridNameSaving || !gridName.trim() || gridName.trim() === (data.gridName || '')} onClick={saveGridName}>
          {gridNameSaving ? 'Сохранение названия…' : 'Сохранить название'}</button>
        {!decalMode && <strong>Область grid · {area.width}×{area.height}</strong>}
        {[
          ['power', data.alwaysPowered, 'Автономное питание'],
          ['gravity', data.forceGravity, 'Постоянная гравитация'],
          ['expeditions', data.expeditions, 'Разрешить вылеты в экспедиции', 'Требуется экспедиционная консоль на борту'],
          ['ignoreAi', data.ignoredByShuttleAi, 'Игнорировать ИИ шаттлов', 'ИИ шаттлов исключает этот грид из списка целей'],
          ['anchor', data.forceAnchored, 'Закрепить грид без якоря', 'Блокирует движение и FTL'],
          ['hideIff', data.hiddenOnIff, 'Скрыть на IFF'],
        ].map(([setting, enabled, label, title]) => (
          <button key={setting} className={enabled ? 'active' : ''} aria-pressed={!!enabled} disabled={pending || !data.radarColor}
            title={title} onClick={() => act('setGridEnvironment', { setting, enabled: !enabled })}>{label}</button>
        ))}
        <ColorSquare label="Цвет на радаре" value={radarColorDraft || data.radarColor || '#ffd700'}
          disabled={pending || !data.radarColor} onChange={value => setRadarColorDraft(value.toLowerCase())} />
        <button disabled={pending || !radarColorDraft || radarColorDraft === data.radarColor?.toLowerCase()}
          onClick={() => act('setGridEnvironment', { setting: 'radarColor', value: radarColorDraft })}>Сохранить цвет</button>
        <button disabled={locked} onClick={() => act('repairConnections', {})}>Починить все соединения</button>
        {!!peerDrafts.peers.length && <><strong>Совместное редактирование</strong>
          {peerDrafts.peers.map(peer => <span key={peer.player}>{peer.name}: {peer.items.length + peer.removedItems.length} правок{peer.expansion && Object.values(peer.expansion).some(Boolean) ? ` · растягивание: ←${peer.expansion.left} →${peer.expansion.right} ↓${peer.expansion.bottom} ↑${peer.expansion.top}` : ''}</span>)}
        </>}
        </section>
        {sectionButton('files')}
        <section className="GridEditor__panelSection" data-panel="files" hidden={activePanel !== 'files'}>
          <button disabled={exporting || data.downloading} onClick={downloadDraft} title="Ctrl+S">{exporting ? 'Сохранение…' : 'Скачать черновик grid'}</button>
          <button disabled={locked || !!changes} onClick={() => act('download', { scope: 'grid' })}>Исходный grid</button>
          <button disabled={locked || !!changes} onClick={() => act('download', { scope: 'map' })}>Скачать карту</button>
        </section>
        {sectionButton('mirror')}
        <section className="GridEditor__panelSection" data-panel="mirror" hidden={activePanel !== 'mirror'}>
        <strong>Зеркальный маппинг</strong>
        <label><input type="checkbox" checked={mirror.enabled} disabled={locked} onChange={event => setMirroring(event.target.checked)} />Дублировать правки</label>
        <GridEditorSelect aria-label="Ось зеркальности" value={mirror.axis} disabled={locked}
          options={[{ value: 'x', label: 'Вертикальная ось' }, { value: 'y', label: 'Горизонтальная ось' }]}
          onChange={axis => { mirrorPairs.current.clear(); setMirror({ ...mirror, axis, center: axis === 'x' ? gridBounds.x + gridBounds.width / 2 : gridBounds.y + gridBounds.height / 2 }); }} />
        <label>Координата оси <input aria-label="Координата оси зеркальности" type="number" step={.5} disabled={locked} value={mirror.center} onChange={event => { mirrorPairs.current.clear(); setMirror({ ...mirror, center: Math.round(Number(event.target.value) * 2) / 2 }); }} /></label>
        </section>
        {sectionButton('reference')}
        <section className="GridEditor__panelSection" data-panel="reference" hidden={activePanel !== 'reference'}>{reference.controls}</section>
        </div>
      </aside>
    </div>
    <div className="GridEditor__viewBar">
      <nav className="GridEditor__sections" aria-label="Разделы редактора">
        <button className={catalogOpen ? 'active' : ''} aria-expanded={catalogOpen} aria-controls={`grid-editor-catalog-${data.token}`}
          onClick={() => catalogOpen ? setCatalogOpen(false) : openCatalog()}><GridIcon name="catalog" />Каталог</button>
        {['layers', 'properties', 'mirror', 'reference', 'issues'].map(id =>
          <button key={id} aria-label={panelNames[id]} title={panelNames[id]} className={panelGroup === id || activePanel === id ? 'active' : ''}
            aria-expanded={activePanel === id} aria-controls={`grid-editor-properties-${data.token}`} onClick={() => togglePanel(id)}>
            <GridIcon name={id} /><span>{panelNames[id]}</span>{id === 'issues' && !!issues.length && <b>{issues.length}</b>}
          </button>)}
      </nav>
      <div className="GridEditor__switches">
        <span>{hover ? `X ${hover.x} · Y ${hover.y}` : 'Координаты grid'}</span>
        <label><input type="checkbox" checked={gridLines} onChange={event => setGridLines(event.target.checked)} />Сетка</label>
        <label><input type="checkbox" checked={mirror.enabled} disabled={locked}
          onChange={event => setMirroring(event.target.checked)} />Зеркальность</label>
        <label title="Показать сети поверх пола"><input type="checkbox" aria-label="Показать сети поверх пола"
          checked={route.visible} onChange={event => route.setVisible(event.target.checked)} />Сети поверх</label>
      </div>
    </div>
    {draggedBrush && <div className="GridEditor__draggedBrush" aria-hidden="true" style={{ left: draggedBrush.x + 12, top: draggedBrush.y + 12 }}>
      <span className="GridEditor__sprite"><Sprite images={draggedBrush.entry.images} color={draggedBrush.entry.kind === 'decal' ? color : undefined} /></span>
      {draggedBrush.entry.name || draggedBrush.entry.id}
    </div>}
    {!!issues.length && <div className="GridEditor__errorBanner" role="alert"><strong>Ошибки: {issues.length}</strong><span>{errors || 'Не удалось сохранить карту'}</span><button onClick={() => showIssue(issues[0])}>Показать на карте</button></div>}
    <footer>
      <div className="GridEditor__quickAccess" aria-label="Hotbar">
        <div className="GridEditor__quickEntries">{Array.from({ length: pageSize }, (_, index) => {
          const slot = page * pageSize + index;
          const saved = (data.hotbar || []).find(entry => entry.slot === slot), entry = saved && visuals.get(`${saved.kind}:${saved.id}`);
          return <button key={slot} data-hotbar-slot={slot} disabled={locked} draggable={false} onPointerDown={event => entry && startBrushDrag(event, entry)}
            aria-label={`Слот ${slot + 1}${saved ? `: ${entry?.name || saved.id}` : ': пусто'}`}
            title={saved ? `${entry?.name || saved.id} · ${saved.id}` : `Слот ${slot + 1}`}
            className={`${entry && brush?.id === entry.id && brush?.kind === entry.kind ? 'active' : ''} ${hotbarDrop === slot ? 'drop' : ''}`}
            onContextMenu={event => { event.preventDefault(); if (!locked && saved) act('hotbarSet', { slot }); }}
            onClick={() => entry ? chooseBrush(entry) : openCatalog()}>
            {entry ? <span className="GridEditor__sprite"><Sprite images={entry.images} color={entry.kind === 'decal' ? color : undefined} /></span> : null}<small>{slot + 1}</small>
          </button>;
        })}</div>
        <div className="GridEditor__pager">
          <button aria-label="Предыдущая страница хотбара" onClick={() => setPage((page + pageCount - 1) % pageCount)}><GridIcon name="left" /></button>
          <span>{page + 1} / {pageCount}</span>
          <button aria-label="Следующая страница хотбара" onClick={() => setPage((page + 1) % pageCount)}><GridIcon name="right" /></button>
        </div>
      </div>
      <span className={errors || data.success === false ? 'error' : ''} role="status" title={errors || data.status}>{errors || data.status}</span>
      <div className="GridEditor__actions">
        <button disabled={pending || !changes} onClick={() => setConfirmClose({ reset: true })}>Сбросить</button>
        <button className="primary" disabled={locked || route.editing || !changes || !!errors} onClick={apply} title={route.editing?'Сначала завершите трассу кнопкой «Трассу в черновик»':undefined}><GridIcon name="check" />{pending ? 'Применение…' : 'Применить'}</button>
      </div>
    </footer>
    {contextMenu && <div className="GridEditor__contextBackdrop" onPointerDown={event => { if (event.target === event.currentTarget) { event.preventDefault(); setContextMenu(null); } }} onContextMenu={event => event.preventDefault()}>
      <div className="GridEditor__radial" role="dialog" aria-label="Меню клетки" style={{ left: contextMenu.x, top: contextMenu.y }}>
        <div className="GridEditor__cellItems"><strong>Клетка {contextMenu.cell.x}, {contextMenu.cell.y}</strong>
          <div>{menuItems.length ? menuItems.map(item => <button key={item.id} className={menuItem?.id === item.id ? 'active' : ''} title={`${item.prototype} · ${item.kind}`} onClick={() => setContextMenu(previous => ({ ...previous, item: item.id }))}>{visual(item)?.name || item.prototype}</button>) : <small>Пустая клетка</small>}</div>
          <button disabled={locked || !menuItems.length} onClick={() => { setSelected(menuItems.map(item => item.id)); setTool('select'); setContextMenu(null); }}>Выбрать всё ({menuItems.length})</button>
          {menuItem && <button disabled={locked || copying} onClick={() => menuAction('copyMatches')}>Копировать однотипные</button>}
        </div>
        {[['select', 'Выбрать'], ['copy', 'Копировать'], ['duplicate', menuItem ? 'Дублировать' : 'Вставить'], ['rotate', 'Повернуть'], ['delete', 'Удалить'], ['pick', 'Пипетка']].map(([action, label], index) => <button key={action} className={`GridEditor__radialAction action-${action}`} disabled={locked || (action === 'duplicate' ? !menuItem && !clipboard.length : !menuItem || action === 'rotate' && menuTargets.every(item => item.kind === 'tile'))}
          style={{ left: `calc(50% + ${Math.cos((index * 60 - 90) * Math.PI / 180) * 132}px)`, top: `calc(50% + ${Math.sin((index * 60 - 90) * Math.PI / 180) * 132}px)` }} onClick={() => menuAction(action)}>{label}</button>)}
      </div>
    </div>}
    {confirmClose && <div className="GridEditor__veil"><div role="dialog" aria-label="Подтверждение редактора"><strong>{confirmClose.reset ? 'Сбросить правки?' : confirmClose.deleteTemplate ? `Удалить шаблон «${confirmClose.name}»?` : 'Отказаться от черновика?'}</strong><p>{confirmClose.reset ? (decalMode ? `Будут сброшены правки слоя декалей ${z}.` : 'Черновик вернётся к исходному состоянию.') : confirmClose.deleteTemplate ? 'Постройки на карте сохранятся.' : `В черновике ${changes} ${changesLabel(changes)}.`}</p><button onClick={() => setConfirmClose(false)}>Продолжить</button><button onClick={() => {
      if (confirmClose.reset) { resetDraft(); setConfirmClose(false); }
      else if (confirmClose === true) act('close'); else if (confirmClose.deleteTemplate) { act('deleteTemplate', { id: confirmClose.deleteTemplate }); setConfirmClose(false); }
      else { act('region', confirmClose); setConfirmClose(false); }
    }}>{confirmClose.reset ? 'Сбросить правки' : confirmClose.deleteTemplate ? 'Удалить шаблон' : confirmClose === true ? 'Отказаться и закрыть' : 'Отказаться и перейти'}</button></div></div>}
    {copyMatches && <div className="GridEditor__veil"><div role="dialog" aria-modal="true" aria-label="Копировать однотипные" className="GridEditor__copyMatches"
      onKeyDown={event => { if (event.key === 'Escape') { event.preventDefault(); setCopyMatches(null); } }}>
      <strong>{visual(copyMatches)?.name || copyMatches.prototype}</strong>
      <button disabled={locked || copying} onClick={() => copyMatching(Infinity)}>На всём гриде</button>
      <label>Радиус в клетках <input aria-label="Радиус копирования" type="number" min="0" step="any" autoFocus
        value={copyRadius} onChange={event => setCopyRadius(event.target.value)} /></label>
      <button disabled={locked || copying || copyRadius === '' || !Number.isFinite(Number(copyRadius)) || Number(copyRadius) < 0}
        onClick={() => copyMatching(Number(copyRadius))}>В радиусе</button>
      <button onClick={() => setCopyMatches(null)}>Отмена</button>
    </div></div>}
    {failure && <div className="GridEditor__veil GridEditor__failure"><div role="alertdialog" aria-modal="true" aria-label="Ошибка редактора grid"><strong>{failure.title}</strong><p>{failure.message}</p>{!!issues.length && <button onClick={() => showIssue(issues[0])}>Показать ошибку на карте</button>}<button className="primary" autoFocus onClick={() => setFailure(null)}>Понятно</button></div></div>}
  </div>;
};
