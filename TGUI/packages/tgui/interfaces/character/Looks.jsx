import { useEffect, useEffectEvent, useMemo, useRef } from 'react';
import { EmbeddedSelect } from '../../components/EmbeddedSelect';
import { ColorSquare } from '../../components/PlayerColorPicker';
import { HairThumbnail } from './HairThumbnail';
import { recoverCyrillicEl } from '../../components/recoverCyrillicEl';
import { filter as fuzzyFilter } from '../fuzzySearch';
import { Action, SymbolIcon } from './Controls';
import './Looks.scss';

const tones = ['#372c30', '#644036', '#a65b38', '#e58446', '#ffc67e', '#ffdda3', '#ede8dc', '#83c4ce', '#8576b5', '#d67191'];
const angles = [['front', 'Спереди'], ['side', 'Сбоку'], ['back', 'Сзади'], ['pair', 'Два вида']];
const eyes = ['#42291f', '#895c3a', '#ca9d47', '#53875c', '#70b3a1', '#5797c4', '#5a6bac', '#9880ca', '#c64b63', '#b8c5cb'];
const batch = 18;

const Palette = ({ label, value, disabled, onChange, palette = tones }) => {
  const custom = !palette.includes(value?.toLowerCase());
  return <div className="GraphitePalette">
    <strong>{label}</strong>
    <div className="GraphiteSwatches">
      {palette.map(color => <button key={color} type="button" aria-label={label + ' · ' + color}
        title={color} aria-pressed={!disabled && value?.toLowerCase() === color} disabled={disabled}
        style={{ backgroundColor: color }} onClick={() => onChange(color)} />)}
    </div>
    <div className="GraphiteCustom" data-chosen={custom && !disabled}>
      <ColorSquare label={label} hideLabel value={value} disabled={disabled} onChange={onChange} />
      <span>Свой цвет</span><small>{value?.toUpperCase()}</small>
    </div>
  </div>;
};

export const Looks = ({ data, act, beard, state = {}, update }) => {
  const part = beard ? 'beard' : 'hair';
  const options = data[part + 'Options'] || [];
  const selected = data[part + 'Style'];
  const locked = data[part + 'Locked'];
  const missing = selected === (beard ? 'FacialHairShaved' : 'HairBald');
  const color = locked ? data.skinColor : data[part + 'Color'];
  const { query = '', count = batch, angle = 'front' } = state;
  const setAngle = angle => update({ query, count, angle });
  const filtered = useMemo(() => fuzzyFilter(options, query, item => item.name + ' ' + item.id), [options, query]);
  const input = useRef(null);
  const grid = useRef(null);
  const more = useRef(null);
  const hasMore = filtered.length > count;
  const faces = { front: data.hairPreviewImage, side: data.hairPreviewSide, back: data.hairPreviewBack };
  const sides = angle === 'pair' ? ['front', 'side'] : [angle];
  const append = () => update({ angle, query, count: count + batch });
  const appendOnScroll = useEffectEvent(append);
  // Observe each new end once, including when a large viewport still has room.
  // Only an explicit button press should move focus. LazySprite gates icon requests.
  useEffect(() => {
    const target = more.current;
    if (!target || !window.IntersectionObserver) return;
    const observer = new IntersectionObserver(entries => {
      if (target !== more.current || !entries.at(-1)?.isIntersecting || target === document.activeElement) return;
      observer.disconnect();
      appendOnScroll();
    }, { root: target.closest('.GraphiteScroll'), rootMargin: '0px 0px 110px' });
    observer.observe(target);
    return () => observer.disconnect();
  }, [count, hasMore, query]);
  const label = beard ? 'Поиск бороды и усов' : 'Поиск причёски';
  const select = value => act(part + '-style', { value });
  const search = text => {
    update({ query: text, count: batch, angle });
    input.current.closest('.GraphiteScroll').scrollTo({ top: 0, behavior: 'instant' });
  };
  const focusAt = index => grid.current?.children[index]?.focus();
  const move = event => {
    const index = Number(event.target.closest('button')?.dataset.index);
    if (!Number.isInteger(index)) return;
    const columns = getComputedStyle(grid.current).gridTemplateColumns.split(' ').length;
    const last = grid.current.childElementCount - 1;
    const next = {
      ArrowLeft: index - 1, ArrowRight: index + 1, ArrowUp: index - columns,
      ArrowDown: index + columns, Home: 0, End: last,
    }[event.key];
    if (next === undefined) return;
    event.preventDefault();
    if (event.key === 'ArrowUp' && next < 0) input.current.focus();
    else focusAt(Math.max(0, Math.min(last, next)));
  };
  const randomize = () => {
    const pool = filtered.filter(item => item.id !== selected);
    if (!pool.length) return;
    const choice = pool[Math.floor(Math.random() * pool.length)];
    const index = filtered.indexOf(choice);
    update({ angle, query, count: Math.max(count, batch * Math.ceil((index + 1) / batch)) });
    select(choice.id);
    requestAnimationFrame(() => focusAt(index));
  };
  return <div className="GraphiteLooks">
    <div className="GraphiteTools">
      {beard && <Palette label="Цвет глаз" value={data.eyeColor} palette={eyes}
        onChange={value => act('eye-color', { value })} />}
      {options.length > 1 && <>
        <Palette label={beard ? 'Цвет бороды' : 'Цвет волос'} value={color}
          disabled={locked || missing} onChange={value => act(part + '-color', { value })} />
        <div className="GraphiteRow">
          <div className="GraphiteSearch">
            <SymbolIcon icon="search" />
            <input ref={input} type="search" aria-label={label} placeholder={label} value={query}
              onChange={event => search(event.target.value)} onKeyDown={event => {
                if (recoverCyrillicEl(event, event.nativeEvent.isComposing)) return;
                if (['Enter', 'ArrowDown'].includes(event.key) && !event.nativeEvent.isComposing && filtered.length) {
                  event.preventDefault();
                  focusAt(0);
                }
                if (event.key === 'Escape' && query) { event.preventDefault(); search(''); }
              }} />
            <small aria-live="polite">{Math.min(count, filtered.length)} из {filtered.length}</small>
            {query && <Action name="Очистить поиск" icon="cross" onClick={() => { search(''); input.current.focus(); }} />}
          </div>
          <div className="GraphiteAngles" role="group" aria-label="Ракурс в списке">
            {angles.map(([id, title]) => <button key={id} type="button"
              aria-pressed={angle === id} onClick={() => setAngle(id)}>{title}</button>)}
          </div>
          <EmbeddedSelect className="GraphiteAngleSelect" aria-label="Ракурс в списке" value={angle}
            onChange={event => setAngle(event.target.value)}>
            {angles.map(([id, title]) => <option value={id} key={id}>{title}</option>)}
          </EmbeddedSelect>
          <Action icon="dice" name="Случайный вариант" disabled={!filtered.some(item => item.id !== selected)} onClick={randomize} />
          <Action icon="expand" name={beard ? 'Все бороды и усы' : 'Все причёски'}
            onClick={() => act('catalog-open', { kind: part })} />
        </div>
      </>}
    </div>
    {options.length <= 1
      ? <p>{beard ? 'Для этой расы нет вариантов бороды.' : 'Для этой расы нет обычных причёсок. Загляните в раздел «Особенности».'}</p>
      : <>
        <div className="GraphiteTiles" data-angle={angle} ref={grid} onKeyDown={move}>
          {filtered.slice(0, count).map((item, index) =>
            <button type="button" key={item.id} data-index={index} aria-pressed={item.id === selected}
              title={item.name} onClick={() => select(item.id)}>
              <div className="GraphiteHeads">
                {sides.map(side =>
                  <HairThumbnail key={side} angle={side} face={faces[side]} item={item} color={color} />)}
              </div>
              <span>{item.name}</span>
              {item.id === selected && <SymbolIcon icon="check" />}
            </button>)}
        </div>
        {!filtered.length && <p role="status">Ничего не найдено</p>}
        {hasMore && <Action ref={more} className="GraphiteMore" icon="down" onClick={() => {
          append();
          requestAnimationFrame(() => focusAt(count));
        }}>Показать ещё · {filtered.length - count}</Action>}
      </>}
  </div>;
};
