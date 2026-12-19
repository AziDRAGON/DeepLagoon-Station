import { useLayoutEffect, useRef, useState } from 'react';
import orbit from '../../../../../Resources/Textures/_DeepLagoon/CharacterEditor/character-orbit.webp';
import { PreviewArousalButton } from '../CharacterAppearance';
import { Action } from './Controls';

// SpriteView is rendered above CEF. Only report geometry when it changes and hide
// the game layer when an in-document popup would otherwise be underneath it.
export const useStage = (act, data, modal, face, zoom, before) => {
  const stage = useRef(null);
  const review = useRef(null);
  const original = useRef(null);
  const comparing = modal === 'review';
  const last = useRef(null);
  useLayoutEffect(() => {
    const target = comparing ? review.current : stage.current;
    if (!target) return;
    let frame;
    const publish = () => {
      const rect = target.getBoundingClientRect();
      if (!rect.width || !rect.height) return;
      const bounds = {
        x: Math.round(rect.left), y: Math.round(rect.top),
        width: Math.round(rect.width), height: Math.round(rect.height),
        originalX: comparing ? Math.round(original.current.getBoundingClientRect().left) : -1,
        face: String(!!face), zoom: String(!!zoom), before: String(!!before),
      };
      const key = JSON.stringify([data.draftId, bounds]);
      if (key !== last.current) {
        last.current = key;
        act('preview-bounds', bounds);
      }
    };
    const schedule = () => {
      if (frame != null) return;
      frame = requestAnimationFrame(() => {
        frame = null;
        publish();
      });
    };
    const observer = new ResizeObserver(schedule);
    observer.observe(target);
    observer.observe(target.closest('.Graphite'));
    const modalBody = target.closest('.GraphiteModal__body');
    if (modalBody) {
      observer.observe(modalBody);
      modalBody.addEventListener('scroll', schedule);
    }
    window.addEventListener('resize', schedule);
    publish();
    return () => {
      observer.disconnect();
      modalBody?.removeEventListener('scroll', schedule);
      cancelAnimationFrame(frame);
      window.removeEventListener('resize', schedule);
    };
  }, [act, comparing, face, zoom, before, data.available, data.draftId, data.mode, data.faceEquipment, data.name]);

  const blocked = !!modal && !comparing;
  useLayoutEffect(() => {
    let frame;
    let previous;
    const check = () => {
      const target = comparing ? review.current : stage.current;
      if (!target) return;
      const popups = document.querySelectorAll('html > .Tooltip, .EmbeddedSelect__menu, .Dropdown__menu');
      const covered = blocked || !!document.querySelector('.GraphiteModal:not(.is-review), .BackpackEditor__backdrop, .EquipmentBrowser__backdrop, .TattooStudio__switch')
        || Array.from(popups).some(popup => {
          const a = popup.getBoundingClientRect();
          const b = target.getBoundingClientRect();
          const left = original.current?.getBoundingClientRect().left ?? b.left;
          return a.width && a.height && a.left < b.right && a.right > left && a.top < b.bottom
            && a.bottom > b.top && Number(getComputedStyle(popup).opacity) > 0;
        });
      if (covered !== previous) {
        previous = covered;
        act('preview-occluded', { value: String(covered) });
      }
    };
    const schedule = () => {
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(check);
    };
    // Ignore style changes inside the editor (lazy thumbnails, animated
    // backgrounds, pen strokes). Only floating panels can cover the doll.
    const observer = new MutationObserver(records => {
      if (records.some(record => record.type === 'childList' ||
        record.target.matches('.Tooltip, .EmbeddedSelect__menu, .Dropdown__menu'))) schedule();
    });
    if (!blocked) {
      observer.observe(document.documentElement, {
        childList: true, subtree: true, attributes: true, attributeFilter: ['style', 'data-popper-placement'],
      });
    }
    window.addEventListener('resize', schedule);
    document.addEventListener('transitionend', schedule, true);
    document.addEventListener('scroll', schedule, true);
    check();
    return () => {
      observer.disconnect();
      cancelAnimationFrame(frame);
      window.removeEventListener('resize', schedule);
      document.removeEventListener('transitionend', schedule, true);
      document.removeEventListener('scroll', schedule, true);
    };
  }, [act, blocked, comparing, data.available]);
  return { stage, review, original };
};

// Keep the planet in the editor's lazy bundle, separate from the live SpriteView.
const backgrounds = ['Орбита', 'Тёмная сетка'];
const Sight = () => <svg className="GraphiteStage__orbit" viewBox="0 0 300 300"
  fill="none" stroke="currentColor" aria-hidden="true" focusable="false">
  <circle cx="150" cy="150" r="127" strokeWidth=".6" opacity=".5" />
  <circle cx="150" cy="150" r="133" strokeDasharray="1 9.45" strokeWidth="4" />
  <circle cx="150" cy="150" r="139" strokeDasharray="43 175.34" strokeDashoffset="21.5" />
  <path d="M1 150h23m252 0h23M150 0v18m0 264v18M43 40v9h-9m221-9v9h9M43 260v-9h-9m221 9v-9h9" />
</svg>;

const directions = ['Спереди', 'Справа', 'Со спины', 'Слева'];
const years = n => n % 100 >= 11 && n % 100 <= 14 ? 'лет'
  : n % 10 === 1 ? 'год' : n % 10 >= 2 && n % 10 <= 4 ? 'года' : 'лет';

export const Stage = ({ data, act, target, canUncover, face, setFace, zoom, setZoom,
  before, setBefore, toggleSlots, slotsOpen }) => {
  const [background, setBackground] = useState(0);
  const drag = useRef(null);
  const wheel = useRef(0);
  const turn = value => act('rotate', { value });
  const cancelDrag = event => {
    if (drag.current?.id === event.pointerId) drag.current = null;
  };
  return <aside className={'GraphiteStage scene-' + background} aria-label="Предпросмотр персонажа">
    <img className="GraphiteStage__sky" src={orbit} draggable={false} alt="" />
    <div className="GraphiteStage__top">
      <Action icon="bg" name="Сменить фон" aria-description={backgrounds[background]}
        title={'Сменить фон · ' + backgrounds[background]}
        onClick={() => setBackground(value => (value + 1) % backgrounds.length)} />
      <span className="GraphiteKicker" title={data.previewJob}>{data.previewJob || 'Предпросмотр'}</span>
      <Action icon="zoom" name="Приблизить персонажа" aria-pressed={zoom} onClick={() => setZoom(!zoom)} />
    </div>
    <div className="GraphiteStage__who">
      <strong title={data.name}>{data.name || 'Без имени'}</strong>
      <small>{data.customSpeciesName || data.speciesName} · {data.age} {years(data.age)}</small>
      {canUncover && !before && <Action className="GraphiteStage__face" aria-pressed={!face}
        name="Только предпросмотр. Снаряжение останется надето" onClick={() => setFace(!face)}>
        {face ? 'Показать вещи' : 'Открыть лицо'}
      </Action>}
    </div>
    <div ref={target} className="GraphiteStage__scene" tabIndex={0} role="group"
      aria-label="Поворот персонажа стрелками, мышью или колёсиком"
      onKeyDown={event => {
        if (['ArrowLeft', 'ArrowRight'].includes(event.key)) {
          event.preventDefault();
          turn(event.key === 'ArrowLeft' ? -1 : 1);
        }
      }}
      onWheel={event => {
        if (event.deltaY && performance.now() - wheel.current > 115) {
          wheel.current = performance.now();
          turn(Math.sign(event.deltaY));
        }
      }}
      onPointerDown={event => {
        if (drag.current) return;
        drag.current = { id: event.pointerId, x: event.clientX };
        event.currentTarget.setPointerCapture(event.pointerId);
      }}
      onPointerCancel={cancelDrag}
      onLostPointerCapture={cancelDrag}
      onPointerUp={event => {
        if (drag.current?.id !== event.pointerId) return;
        const delta = event.clientX - drag.current.x;
        drag.current = null;
        if (Math.abs(delta) > 18) turn(Math.sign(delta));
      }}>
      {background === 1 && <>
        <Sight />
        {!zoom && <div className="GraphiteStage__floor"
          style={{ '--body-height': (before ? data.originalHeight : data.height) || 1 }} />}
      </>}
    </div>
    <div className="GraphiteStage__controls">
      <div>
        <Action name="Повернуть влево" icon="left" onClick={() => turn(-1)} />
        <span className={before ? 'is-changed' : ''}>{before ? 'До правок' : directions[data.rotation / 2] || directions[0]}</span>
        <Action name="Повернуть вправо" icon="right" onClick={() => turn(1)} />
      </div>
      <div>
        <Action icon="shirt" name={data.mode === 'markings' ? 'В этом разделе одежда скрыта' : 'Показать или скрыть экипировку'}
          disabled={data.mode === 'markings'} aria-pressed={data.showClothes} onClick={() => act('clothes')}><span>Одежда</span></Action>
        <Action name="Сравнить с сохранённым образом" icon="compare" aria-pressed={before}
          disabled={!data.dirty} onClick={() => setBefore(!before)}><span>До правок</span></Action>
        <Action icon="bag" name="Слоты и руки" aria-expanded={slotsOpen} onClick={toggleSlots} />
      </div>
      <PreviewArousalButton data={data} act={act} />
    </div>
  </aside>;
};

export const Comparison = ({ data, act, targets, save }) => <>
  <div className="GraphiteComparison">
    <div><b>Сохранено</b><div ref={targets.original} /></div>
    <div><b>С правками</b><div ref={targets.review} /></div>
  </div>
  <div className="GraphiteRow">
    <Action icon="right" onClick={() => act('rotate', { value: 1 })}>Повернуть</Action>
    {save}
  </div>
  <div className="GraphiteDiff">
    <strong>{data.dirty ? 'Изменения' : data.name + ' · Сохранено'}</strong>
    {data.changes?.map(item => <div key={item.label}><span>{item.label}</span>
      {(item.before || item.after) && <span>{item.before || '—'} → <b>{item.after || '—'}</b></span>}</div>)}
  </div>
</>;
