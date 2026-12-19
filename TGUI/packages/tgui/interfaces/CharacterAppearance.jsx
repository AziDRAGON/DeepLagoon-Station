import { useLayoutEffect, useRef, useState } from 'react';
import { Button } from '../components';
import { ColorSquare } from '../components/PlayerColorPicker';
import { EmbeddedSelect } from '../components/EmbeddedSelect';
import { TattooEditor } from './TattooStudio';
import { MarkingCatalog } from './character/Markings';
export { MarkingChoices } from './character/Markings';

const MarkingRow = ({ marking, identity, act, capture }) => <div
  className="CharacterEditor__markingRow CharacterEditor__markingRow--selected"
  data-marking-key={identity} data-marking-id={marking.id} role="group" aria-label={'Выбрано: ' + marking.name}
  onContextMenu={event => { event.preventDefault(); act('marking-remove', { index: marking.index }); }}>
  <strong>{marking.name}</strong>
  {marking.paired && <label className="CharacterEditor__markingSide"><span>Сторона</span><EmbeddedSelect aria-label={'Сторона: ' + marking.name}
    value={marking.side || 'both'} onChange={event => act('marking-side', { index: marking.index, value: event.target.value })}>
    <option value="left">Левая</option><option value="right">Правая</option><option value="both">Обе</option>
  </EmbeddedSelect></label>}
  <div className="CharacterEditor__markingColorSettings">
    <div className="CharacterEditor__markingColors">
      {(marking.colors || []).map((color, layer) => <div className="CharacterEditor__markingColorLayer" key={layer}>
        <ColorSquare label={'Цвет ' + (layer + 1) + ': ' + marking.name} value={color.name} disabled={marking.locked}
          onChange={value => act('marking-color', { index: marking.index, layer, value })} />
        {marking.canGlow && <label className="CharacterEditor__markingGlow"><input type="checkbox" disabled={marking.glowLocked}
          aria-label={'Свечение цвета ' + (layer + 1) + ': ' + marking.name} checked={!marking.glowLocked && !!color.glow}
          onChange={() => act('marking-glow', { index: marking.index, layer })} /><span>{marking.glowLocked ? '🔒 Свечение' : 'Свечение'}</span></label>}
      </div>)}
    </div>
    {marking.canGlow && marking.glowLocked && <small>Доступно с подпиской «Импульс» и выше.</small>}
  </div>
  <div className="CharacterEditor__markingActions">
    <Button role="button" aria-label={'Удалить: ' + marking.name} icon="times" onClick={() => act('marking-remove', { index: marking.index })} />
    <Button role="button" aria-label={'Выше: ' + marking.name} onClick={() => { capture(); act('marking-move', { index: marking.index, value: -1 }); }}>↑</Button>
    <Button role="button" aria-label={'Ниже: ' + marking.name} onClick={() => { capture(); act('marking-move', { index: marking.index, value: 1 }); }}>↓</Button>
  </div>
</div>;
const SelectedMarkings = ({ selected, act }) => {
  const list = useRef(null), before = useRef(null), animations = useRef([]);
  const [collapsed, setCollapsed] = useState({});
  const nodes = () => [...list.current.querySelectorAll('[data-marking-key]')];
  const capture = () => { before.current = new Map(nodes().map(node => [node.dataset.markingKey, node.getBoundingClientRect()])); };
  useLayoutEffect(() => {
    if (!before.current) return;
    const old = before.current; before.current = null;
    animations.current.forEach(animation => animation.cancel()); animations.current = [];
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    for (const node of nodes()) {
      const previous = old.get(node.dataset.markingKey), next = node.getBoundingClientRect();
      if (!previous) continue;
      const x = previous.left - next.left, y = previous.top - next.top;
      if (Math.abs(x) < 1 && Math.abs(y) < 1) continue;
      animations.current.push(node.animate([{ transform: `translate(${x}px, ${y}px)` }, { transform: 'translate(0, 0)' }],
        { duration: 280, easing: 'cubic-bezier(.2,.7,.2,1)' }));
    }
  });
  useLayoutEffect(() => () => animations.current.forEach(animation => animation.cancel()), []);
  const occurrences = new Map(), groups = new Map();
  for (const marking of selected) {
    const count = occurrences.get(marking.id) || 0; occurrences.set(marking.id, count + 1);
    const id = marking.categoryId || marking.category || 'Special';
    if (!groups.has(id)) groups.set(id, { name: marking.category || id, entries: [] });
    groups.get(id).entries.push({ marking, identity: marking.id + ':' + count });
  }
  return <div ref={list} className="CharacterEditor__selectedMarkings">{[...groups].map(([id, group]) =>
    <section className="CharacterEditor__selectedCategory" key={id} data-marking-category={id} aria-label={group.name}>
      <h3><button type="button" aria-expanded={!collapsed[id]} onClick={() => setCollapsed(previous => ({ ...previous, [id]: !previous[id] }))}>
        <span aria-hidden="true">{collapsed[id] ? '▸' : '▾'}</span><strong>{group.name}</strong><span>{group.entries.length}</span>
      </button></h3>
      {!collapsed[id] && group.entries.map(({ marking, identity }) => <MarkingRow key={identity}
        identity={identity} marking={marking} act={act} capture={capture} />)}
    </section>)}
  </div>;
};
export const PreviewArousalButton = ({ data, act }) => data.canPreviewAroused && <Button role="button" className="CharacterEditor__previewArousal"
  aria-label="Возбуждённое состояние" aria-pressed={!!data.previewAroused} selected={!!data.previewAroused}
  onClick={() => act('preview-arousal')}>Возбуждённое состояние</Button>;
export const CharacterAppearance = ({ data, act, tattoos, onUnfinished, unfinished }) => tattoos
  ? <section className="GraphiteTattoos" aria-label="Татуировки" data-count={data.tattooEditor?.tattoos?.length || 0}>
      <strong>Татуировки · {data.tattooEditor?.tattoos?.length || 0}</strong>
      <Button color="bad" disabled={unfinished || !data.tattooEditor?.tattoos?.length || data.tattooEditor?.fileBusy || data.tattooEditor?.banned}
        onClick={() => act('tattoo-clear')}>Очистить все татуировки</Button>
      <TattooEditor key={data.draftId} data={data.tattooEditor} act={act} active onUnfinished={onUnfinished} />
    </section>
  : <MarkingCatalog data={data} act={act}>
      <SelectedMarkings selected={data.markings || []} act={act} />
    </MarkingCatalog>;
