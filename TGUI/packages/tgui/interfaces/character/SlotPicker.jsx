import { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { LazySprite } from '../../components/LazySprite';
import { TintedSprite } from '../../components/PlayerTheme';
import { recoverCyrillicEl } from '../../components/recoverCyrillicEl';
import { rank } from '../fuzzySearch';
import { Action, SymbolIcon } from './Controls';

const pageSize = 24;
// A late response can outlive the slots panel, including a close and reopen.
let nextRequest = 0;

export function useSlotPicker(data, act) {
  const [active, setActive] = useState(null);
  const dismiss = useCallback((manual = true) => {
    if (manual) act('preview-choices-close', { request: active.request });
    setActive(null);
    if (active.button.isConnected) active.button.focus({ preventScroll: true });
  }, [active, act]);

  const trigger = (slot, hand = false) => {
    const expanded = active?.target === slot.id && active?.hand === hand;
    return {
      'data-slot-trigger': true, 'aria-haspopup': 'dialog', 'aria-expanded': expanded,
      onClick: event => {
        if (expanded) return dismiss();
        const request = ++nextRequest;
        const { draftId } = data;
        setActive({ request, draftId, target: slot.id, hand, name: slot.name, button: event.currentTarget });
        act('preview-choices', { request, draftId, target: slot.id, hand: String(hand) });
      },
    };
  };

  return {
    trigger,
    picker: active && <SlotPicker key={active.request} active={active} reply={data.quickPicker}
      act={act} dismiss={dismiss} />,
  };
}

// Stay in the inventory cell. In two columns use the space alongside the
// clicked row. In a narrow cell place the list above or below the button.
const place = (node, anchor, hand) => {
  const panel = node.parentElement.getBoundingClientRect();
  const row = anchor.getBoundingClientRect();
  const gap = 6;
  const left = row.left - panel.left;
  const right = row.right - panel.left;
  const top = row.top - panel.top;
  const bottom = row.bottom - panel.top;
  const side = Math.max(left, panel.width - right) - 2 * gap;
  const beside = !hand && side >= 290;
  const lowerEdge = hand ? panel.height : node.parentElement.querySelector('.GraphiteInventoryFooter').getBoundingClientRect().top - panel.top;
  const above = hand || top > lowerEdge - bottom;
  const width = Math.min(408, beside ? side : panel.width - 2 * gap);
  const room = (above ? top : lowerEdge - bottom) - 2 * gap;
  const height = Math.min(444, lowerEdge - 2 * gap, beside ? Infinity : Math.max(184, room));
  const x = beside ? (left > panel.width - right ? left - width - gap : right + gap) : left;
  const y = beside ? top : above ? top - height - gap : bottom + gap;
  node.style.width = width + 'px';
  node.style.height = height + 'px';
  node.style.left = Math.max(gap, Math.min(panel.width - gap - width, x)) + 'px';
  node.style.top = Math.max(gap, Math.min(lowerEdge - gap - height, y)) + 'px';
};

const nameOf = ({ item }) => item.customName || item.name;
const roleItem = ({ kind, item }) => kind === 'job' || (kind === 'hand' && item.jobItem);

const Choice = ({ entry, choose, sending }) => {
  const { item, kind } = entry;
  const role = roleItem(entry);
  const cost = Number(item.cost || 0);
  const price = role && !item.costInPoints ? (cost ? '$' + cost.toLocaleString('ru-RU') : '') : cost + ' очк.';
  const source = role ? item.groupName || 'По роли' : item.special ? 'Специальное' : 'Личные вещи';
  const reason = (!item.allowed || !item.canSelect) && (item.reason || (!item.canSelect && 'Недоступно'));
  const label = nameOf(entry);
  const color = item.color?.slice(0, 7) || '#ffffff';
  return <button type="button" className="SlotPicker__item" data-kind={kind} data-id={item.id}
    aria-pressed={!!item.selected} disabled={sending || !item.canSelect} onClick={() => choose(entry)}
    title={[item.selected && 'Снять', label, source, item.donor, reason].filter(Boolean).join(' · ')}>
    <span className="CharacterEditor__sprite">
      {item.iconId ? <LazySprite id={item.iconId} color={color} />
        : item.images?.length ? item.images.map((image, index) =>
          <TintedSprite key={index} image={image.url} color={color} baseColor={image.color} />)
          : <SymbolIcon icon="box" />}
    </span>
    <span className="SlotPicker__name">
      <strong>{label}</strong>
      <small>{source}{item.donor && ' · ' + item.donor}</small>
      {reason && <small className="SlotPicker__reason">{reason}</small>}
    </span>
    <span className="SlotPicker__cost">{price}</span>
    <SymbolIcon icon={item.selected ? 'check' : item.canSelect ? 'plus' : 'info'} />
  </button>;
};

const SlotPicker = ({ active, reply, act, dismiss }) => {
  const root = useRef(null);
  const search = useRef(null);
  const list = useRef(null);
  const [options, setOptions] = useState(null);
  const [sending, setSending] = useState(false);
  const [query, setQuery] = useState('');
  const [page, setPage] = useState(0);

  useLayoutEffect(() => {
    if (reply?.request !== active.request) return;
    if (reply.applied) return dismiss(false);
    if ((reply.revision ?? 0) < (options?.revision ?? 0)
      || (reply.target != null && reply.target !== active.target)
      || (reply.hand != null && reply.hand !== active.hand)) return;
    setOptions(reply);
    setSending(false);
  }, [reply, active, dismiss, options?.revision]);

  useLayoutEffect(() => {
    const node = root.current;
    const anchor = active.hand ? active.button : active.button.parentElement;
    const arrange = () => place(node, anchor, active.hand);
    const escape = event => {
      if (event.key !== 'Escape' || event.isComposing) return;
      event.preventDefault();
      event.stopPropagation();
      dismiss();
    };
    const outside = event => {
      if (node.contains(event.target)) return;
      if (event.type === 'click' && event.target.closest('[data-slot-trigger], [data-slot-exit], .GraphiteStage [aria-expanded]')) return;
      if (event.type === 'click' && !event.target.closest('[data-slot-remove]')) {
        event.preventDefault();
        event.stopPropagation();
      }
      dismiss();
    };
    arrange();
    search.current.focus({ preventScroll: true });
    const resize = new ResizeObserver(arrange);
    resize.observe(node.parentElement);
    resize.observe(anchor);
    const scroller = anchor.parentElement;
    scroller.addEventListener('scroll', arrange);
    document.addEventListener('keydown', escape, true);
    document.addEventListener('click', outside, true);
    document.addEventListener('contextmenu', outside, true);
    return () => {
      resize.disconnect();
      scroller.removeEventListener('scroll', arrange);
      document.removeEventListener('keydown', escape, true);
      document.removeEventListener('click', outside, true);
      document.removeEventListener('contextmenu', outside, true);
    };
  }, [active, dismiss]);

  const entries = useMemo(() => {
    if (!options) return [];
    const selected = [];
    const rest = [];
    const add = (kind, items) => {
      for (const item of items || []) (item.selected ? selected : rest).push({ kind, item });
    };
    if (active.hand) add('hand', options.handItems);
    else {
      add('job', options.jobItems);
      add('personal', options.personalItems);
    }
    return selected.concat(rest);
  }, [options, active.hand]);
  const matches = useMemo(() => query.trim()
    ? rank(entries, query, nameOf, ({ item }) => [item.name, item.groupName, item.id].filter(Boolean).join(' '))
    : entries, [entries, query]);
  const pages = Math.ceil(matches.length / pageSize);
  const current = Math.min(page, Math.max(0, pages - 1));
  useLayoutEffect(() => { list.current.scrollTop = 0; }, [query, current]);

  const choose = ({ kind, item }) => {
    if (sending || !item.canSelect) return;
    setSending(true);
    act('preview-equip', { request: active.request, draftId: active.draftId, revision: options.revision ?? 0, kind,
      id: item.id, group: item.group ?? '', handKey: item.handKey ?? '' });
  };

  return <section className="SlotPicker" ref={root} role="dialog" aria-label={'Выбор · ' + active.name}
    aria-busy={!options || sending}>
    <header>
      <strong title={active.name}>{active.name}</strong>
      <Action icon="cross" name="Закрыть выбор" onClick={() => dismiss()} />
    </header>
    <div className="SlotPicker__tools">
      <label className="GraphiteSearch">
        <SymbolIcon icon="search" />
        <input type="search" className="SlotPicker__search" placeholder="Поиск" aria-label="Поиск снаряжения"
          ref={search} value={query} onKeyDown={recoverCyrillicEl}
          onChange={event => { setQuery(event.target.value); setPage(0); }} />
        {query && <Action icon="cross" name="Очистить поиск" onClick={() => {
          setQuery(''); setPage(0); search.current.focus({ preventScroll: true });
        }} />}
      </label>
      {pages > 1 && <>
        <Action name="Назад" icon="left" disabled={!current} onClick={() => setPage(current - 1)} />
        <span>{current + 1}/{pages}</span>
        <Action name="Далее" icon="right" disabled={current + 1 === pages} onClick={() => setPage(current + 1)} />
      </>}
    </div>
    {options?.error && <div role="alert">{options.error}</div>}
    <div className="SlotPicker__list" ref={list}>
      {matches.slice(current * pageSize, (current + 1) * pageSize).map(entry =>
        <Choice key={entry.item.handKey || [entry.kind, entry.item.group, entry.item.id].join('/')}
          entry={entry} choose={choose} sending={sending} />)}
      {!matches.length && !options?.error && <div role="status">{!options ? 'Загрузка…'
        : query.trim() ? 'Ничего не найдено' : 'Нет подходящих вещей'}</div>}
    </div>
    {options && <footer>
      {options.points != null && <span>Очки {options.points} / {options.maxPoints}</span>}
      {options.jobPoints != null && <span>Очки формы {options.jobPoints}</span>}
      {options.balance != null && <span>{options.balance}</span>}
    </footer>}
  </section>;
};
