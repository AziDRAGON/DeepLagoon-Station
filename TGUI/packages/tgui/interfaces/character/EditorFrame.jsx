import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { EmbeddedSelect } from '../../components/EmbeddedSelect';
import { LazySprite } from '../../components/LazySprite';
import { TintedSprite } from '../../components/PlayerTheme';
import { Action, SymbolIcon } from './Controls';
import { Comparison, Stage, useStage } from './Stage';
import { useSlotPicker } from './SlotPicker';
import './Inventory.scss';

const icons = {
  appearance: 'user', markings: 'style', voice: 'voice', flavor: 'note', jobs: 'case',
  traits: 'trait', company: 'corp', equipment: 'bag', saved: 'box', settings: 'settings',
};
const sections = { hair: 'Причёска', face: 'Лицо', body: 'Тело', markings: 'Особенности', tattoos: 'Татуировки' };
const titles = {
  menu: 'Меню редактора', people: 'Персонажи', stats: 'Статистика', review: 'Сравнение профиля',
  jobs: 'Если роль недоступна', slots: 'Слоты и руки', switch: 'Сохранить изменения?', transfer: 'Импорт и экспорт',
};

export function usePages(data, act) {
  // The existing client serves hair, face and body in the basic catalogue.
  // Markings and tattoos use their own catalogue and unclothed doll.
  const [last, setLast] = useState('hair');
  const [editing, setEditing] = useState(false);
  const detailed = last === 'markings' || last === 'tattoos';
  const page = data.mode === 'markings' ? (detailed ? last : 'markings')
    : data.mode === 'appearance' && editing && !detailed ? last : data.mode;
  const tabs = (data.tabs || []).slice().sort((a, b) =>
    Object.keys(icons).indexOf(a.mode) - Object.keys(icons).indexOf(b.mode));
  const active = page in sections ? 'markings' : page;
  const select = (mode, part = last) => {
    const look = mode === 'markings';
    const target = look && ['hair', 'face', 'body'].includes(part) ? 'appearance' : mode;
    const tab = tabs.find(item => item.mode === target);
    if (!tab) return;
    if (look) setLast(part);
    setEditing(look);
    if (target !== data.mode) act('select-tab', { value: tab.id });
  };
  return { page, active, tabs, select };
}

export const Modal = ({ title, close, children, review }) => {
  const panel = useRef(null);
  useLayoutEffect(() => {
    const previous = document.activeElement;
    panel.current.focus({ preventScroll: true });
    return () => { if (previous?.isConnected) previous.focus({ preventScroll: true }); };
  }, []);
  return <div className="GraphiteBackdrop" onClick={event => {
    if (event.currentTarget === event.target) close();
  }}>
    <section className={'GraphiteModal' + (review ? ' is-review' : '')} tabIndex={-1}
      ref={panel} role="dialog" aria-modal="true" aria-label={title} onKeyDown={event => {
        if (event.key !== 'Tab') return;
        const buttons = panel.current.querySelectorAll('button:not(:disabled),[tabindex="0"]');
        const edge = buttons[event.shiftKey ? 0 : buttons.length - 1];
        if (event.target === edge || event.target === panel.current) {
          event.preventDefault();
          buttons[event.shiftKey ? buttons.length - 1 : 0]?.focus();
        }
      }}>
      <header><h2>{title}</h2><Action name="Закрыть окно" icon="cross" onClick={close} /></header>
      <div className="GraphiteModal__body">{children}</div>
    </section>
  </div>;
};

const Switcher = ({ data, act, open, close, created, create }) => {
  const [deleting, setDeleting] = useState(null);
  const card = useRef(null);
  const setup = data.setup;
  useLayoutEffect(() => {
    card.current?.focus({ preventScroll: true });
    card.current?.scrollIntoView({ block: 'nearest' });
  }, [created]);
  return <>
    <Action icon="plus" className="is-primary" disabled={!setup.canCreate} onClick={create}>Создать персонажа</Action>
    {setup.characters.map(item => {
      const current = item.slot === setup.selected;
      return <div className="GraphiteRow" key={item.slot}>
        <button type="button" className="GraphitePerson" aria-pressed={current}
          ref={item.slot === created ? card : null} onClick={() => {
            if (!current) act('setup/select', { slot: item.slot });
            close();
          }}>
          <SymbolIcon icon="user" />
          <span><b>{item.name}</b><small>
            {current ? 'Текущий профиль' : item.slot === created ? 'Создан · открыть' : item.species}
            {item.balance && ' · ' + item.balance}</small></span>
          <SymbolIcon icon={current ? 'check' : 'right'} />
        </button>
        {!current && (deleting === item.slot
          ? <><Action className="is-danger" onClick={() => {
            act('setup/delete', { slot: item.slot });
            setDeleting(null);
          }}>Подтвердить удаление</Action><Action onClick={() => setDeleting(null)}>Отмена</Action></>
          : <Action icon="trash" name={'Удалить · ' + item.name} onClick={() => setDeleting(item.slot)} />)}
      </div>;
    })}
    <div className="GraphiteRow"><Action icon="stats" onClick={() => open('stats')}>Статистика</Action>
      {setup.notes && <Action icon="note" onClick={() => act('setup/notes')}>Заметки администрации</Action>}
    </div>
  </>;
};

const Slots = ({ data, act, panel, close, equipment }) => {
  const { trigger, picker } = useSlotPicker(data, act);
  return <section className="GraphiteInventory" role="dialog" aria-label={titles.slots} ref={panel} tabIndex={-1}>
    <header>
      <h2>{titles.slots}</h2>
      {data.showClothes === false && <small title="Выбранная одежда появится при включении показа одежды">
        Одежда скрыта
      </small>}
      <Action icon="cross" name="Закрыть слоты и руки" data-slot-exit onClick={close} />
    </header>
    <div className="GraphiteSlots" aria-label="Экипировка" role="group">
      {data.previewSlots.map(slot => {
        const occupied = !!slot.item || !!slot.images.length;
        const remove = () => act('preview-slot-remove', { value: slot.id });
        return <div key={slot.id} data-occupied={occupied}>
          <Action name={slot.name} title={slot.item ? slot.name + ' · ' + slot.item : slot.name}
            aria-pressed={slot.selected} {...trigger(slot)} onContextMenu={event => {
              event.preventDefault();
              if (occupied) remove();
            }}>
            <span className="CharacterEditor__sprite">
              {slot.images.length ? slot.images.map((image, i) =>
                <TintedSprite key={i} image={image.url} color={image.color} />)
                : slot.background && <img src={slot.background} alt="" />}
            </span>
            <span className="GraphiteSlotText">
              <b>{slot.name}</b>
              {slot.item && <small>{slot.item}</small>}
            </span>
          </Action>
          {occupied && <Action name={'Снять · ' + slot.name} icon="cross" data-slot-remove onClick={remove} />}
        </div>;
      })}
    </div>
    <div className="GraphiteInventoryFooter">
      <div className="GraphiteInventoryHands" role="group" aria-label="Руки">
        {data.previewHands.map(hand => <Action key={hand.id} name={hand.name} aria-pressed={hand.selected}
          title={hand.item ? hand.name + ' · ' + hand.item : hand.name}
          {...trigger(hand, true)}>
          <span className="CharacterEditor__sprite">
            {hand.background && <img className="CharacterEditor__handBackground" src={hand.background} alt="" />}
            {hand.iconId && <LazySprite id={hand.iconId} color={hand.color?.slice(0, 7) || '#ffffff'} />}
          </span>
          <span>{hand.name}</span>
        </Action>)}
      </div>
      <Action icon="bag" data-slot-exit onClick={() => { equipment(); act('equipment/all-slots'); }}>Всё снаряжение</Action>
    </div>
    {picker}
  </section>;
};

export const EditorFrame = ({ data, act, nav, pipette, editingField, drawing, children }) => {
  const { page, tabs, active } = nav;
  const returnToDrawing = () => {
    const tools = body.current?.querySelector('.TattooStudio__tools');
    tools?.scrollIntoView({ block: 'center' });
    tools?.querySelector('button:enabled')?.focus({ preventScroll: true });
  };
  const select = (mode, part) => {
    if (drawing) { returnToDrawing(); return; }
    if (requested === 'slots') open(null);
    if (body.current) positions.current[page] = body.current.scrollTop;
    nav.select(mode, part);
  };
  const { setup } = data;
  const current = tabs.find(tab => tab.mode === active);
  const [popup, setPopup] = useState(null);
  const statsSource = useRef(null);
  const open = next => {
    if (next === 'stats') statsSource.current = popup;
    setPopup(next);
  };
  const [created, setCreated] = useState(null);
  const pending = setup?.characters?.find(item => item.slot === data.pendingSlot);
  const requested = pending ? 'switch' : popup;
  // Keep the current editor and its live sprite together while the first inventory
  // request is in flight. A species with no hands or no slots returns empty arrays.
  const waitingForSlots = requested === 'slots'
    && (!Array.isArray(data.previewSlots) || !Array.isArray(data.previewHands));
  const slotsOpen = requested === 'slots' && !waitingForSlots;
  const modal = requested === 'slots' ? null : requested;
  const slotPanel = useRef(null);
  const slotTrigger = useRef(null);
  const toggleSlots = event => {
    if (drawing) returnToDrawing();
    else if (requested === 'slots') open(null);
    else {
      slotTrigger.current = event.currentTarget;
      open('slots');
    }
  };
  useLayoutEffect(() => {
    if (slotsOpen) slotPanel.current.focus({ preventScroll: true });
    else if (requested !== 'slots') {
      if (!requested && document.activeElement === document.body && slotTrigger.current?.isConnected)
        slotTrigger.current.focus({ preventScroll: true });
      slotTrigger.current = null;
    }
  }, [requested, slotsOpen]);
  useLayoutEffect(() => {
    if (requested !== 'slots') return;
    act('preview-slots', { value: 'true' });
    return () => act('preview-slots', { value: 'false' });
  }, [requested, act, data.draftId]);
  const [before, setBefore] = useState(false);
  const changes = JSON.stringify(data.changes);
  const [zoom, setZoom] = useState(false);
  const [face, setFace] = useState(true);
  const canUncover = data.faceEquipment && (page === 'hair' || page === 'face');
  const targets = useStage(act, data, modal, canUncover && face, zoom, before && data.dirty);
  const body = useRef(null);
  const positions = useRef({});
  const existing = useRef(null);
  const modified = data.dirty || editingField || drawing;
  const canSave = modified && data.traitsValid !== false && !data.editorBusy;

  useLayoutEffect(() => {
    body.current.scrollTo({ top: positions.current[page] || 0, behavior: 'instant' });
    setBefore(false);
    setFace(true);
  }, [page]);
  useEffect(() => { setBefore(false); }, [changes, data.draftId]);
  useEffect(() => {
    if (!existing.current) return;
    const added = setup?.characters?.find(item => !existing.current.has(item.slot));
    if (added) setCreated(added.slot);
    if (added || !setup?.canCreate) existing.current = null;
  }, [setup?.characters, setup?.canCreate]);

  const close = () => {
    if (pending) act('setup/cancel-switch');
    open(modal === 'stats' ? statsSource.current : null);
  };
  const create = () => {
    if (drawing) returnToDrawing();
    if (drawing || !setup?.canCreate || existing.current) return;
    existing.current = new Set(setup.characters.map(item => item.slot));
    setCreated(null);
    open('people');
    act('setup/create');
  };
  const send = (action, params) => { close(); act(action, params); };
  const save = drawing ? <Action className="is-primary" onClick={returnToDrawing}>К рисунку</Action> : <Action icon="save" className="is-primary" disabled={!canSave}
    name={data.traitsValid === false ? 'Проверьте выбранные черты' : 'Сохранить'}
    onClick={() => send('save')}>Сохранить</Action>;
  const toggleSize = () => send('window-maximize', { value: !data.maximized });
  const undoDraft = () => send('draft-undo');
  const redoDraft = () => send('draft-redo');
  const expand = <Action icon="expand" name={data.maximized ? 'Свернуть' : 'Развернуть'}
    onClick={toggleSize} />;
  const openPeople = () => drawing ? returnToDrawing() : open('people');
  const people = setup && <Action className="GraphiteProfile" name={'Персонажи · ' + data.name}
    onClick={openPeople} icon={data.profilePortrait ? undefined : 'user'}>
    {data.profilePortrait && <img className="GraphiteAvatar" src={data.profilePortrait} alt="" />}
    <span><small>Персонажи</small><b>{data.name}</b></span><SymbolIcon icon="down" />
  </Action>;
  const undo = <Action icon="reset" name="Отменить последнее изменение · Ctrl+Z" disabled={drawing || !data.canUndo}
    onClick={undoDraft} />;
  const redo = <Action icon="reset" className="is-redo" name="Вернуть изменение · Ctrl+Y" disabled={drawing || !data.canRedo}
    onClick={redoDraft} />;

  useEffect(() => {
    const onKey = event => {
      if (event.defaultPrevented || event.isComposing || (!requested && document.querySelector('[aria-modal=true]')) || document.querySelector('.EmbeddedSelect__menu')) return;
      if (event.key === 'Escape' && requested) {
        event.preventDefault();
        close();
        return;
      }
      if (requested || !(event.ctrlKey || event.metaKey)) return;
      if (drawing) {
        if (event.code === 'KeyS') { event.preventDefault(); returnToDrawing(); }
        return;
      }
      if (event.code === 'KeyS') {
        event.preventDefault();
        if (event.target.matches('input,textarea')) event.target.blur();
        act('save');
      }
      if (!['KeyZ', 'KeyY'].includes(event.code) || event.target.closest('input,textarea,[contenteditable=true]')) return;
      event.preventDefault();
      if (event.code === 'KeyY' || event.shiftKey) {
        if (data.canRedo) act('draft-redo');
      } else if (data.canUndo) act('draft-undo');
    };
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, [act, requested, data.canUndo, data.canRedo, drawing]);
  return <>
    <header className="GraphiteHeader">
      <div className="GraphiteBrand">
        <SymbolIcon icon="lagoon" />
        <span className="GraphiteKicker">Deep Lagoon</span><strong>Редактор персонажа</strong>
      </div>
      {people}
      <div className="GraphiteSpace" />
      {setup && <Action className="GraphiteNew" icon="plus" aria-haspopup="dialog" onClick={openPeople}>Создать</Action>}
      {modified && <Action className="GraphiteStatus is-changed" icon="edit"
        name="Сравнить с сохранённым профилем" onClick={() => drawing ? returnToDrawing() : open('review')}>
        <span>Не сохранено</span>
      </Action>}
      <div className="GraphiteHistory">{undo}{redo}</div>
      {modified ? save : <span className="GraphiteSaved" role="status"><SymbolIcon icon="check" />Сохранено</span>}
      <Action icon="more" name="Меню редактора" onClick={() => drawing ? returnToDrawing() : open('menu')} />
      {expand}
      {setup && <Action icon="cross" name="Закрыть" onClick={() => act('setup/close', { drawing: String(drawing), draftId: data.draftId })} />}
    </header>
    <div className="GraphiteMain" aria-busy={waitingForSlots}>
      <nav className="GraphiteRail" aria-label="Разделы редактора">
        {people}
        {tabs.map(tab => <div key={tab.id} className={'GraphiteLink link-' + tab.mode}>
          {tab.mode === 'appearance' && <div className="GraphiteKicker">Персонаж</div>}
          {tab.mode === 'jobs' && <div className="GraphiteKicker">Служба</div>}
          <Action icon={icons[tab.mode] || 'note'} aria-current={tab.mode === active ? 'page' : undefined}
            onClick={() => select(tab.mode)}>{tab.name}</Action>
        </div>)}
      </nav>
      <Stage data={data} act={act} target={targets.stage} canUncover={canUncover}
        face={face} setFace={setFace} zoom={zoom} setZoom={setZoom} before={before && data.dirty}
        setBefore={setBefore} toggleSlots={toggleSlots} slotsOpen={slotsOpen} />
      <main className="GraphiteWork" inert={slotsOpen || undefined}>
        <div className="GraphiteTitle">
          <h2>{current?.name}</h2>
          <EmbeddedSelect className="GraphiteMini" value={active} aria-label="Раздел редактора"
            onChange={event => select(event.target.value)}>
            {tabs.map(tab => <option key={tab.id} value={tab.mode}>{tab.name}</option>)}
          </EmbeddedSelect>
          <EmbeddedSelect className={'GraphiteParts' + (active === 'markings' ? '' : ' is-reserved')} value={active === 'markings' ? page : ''} aria-label="Раздел внешности"
            disabled={active !== 'markings'} onChange={event => select('markings', event.target.value)}>
            {Object.entries(sections).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
          </EmbeddedSelect>
          {page === 'jobs' && <Action icon="settings" className="GraphiteTitleTool"
            name="Если роль недоступна" onClick={() => open('jobs')}><span>Если роль недоступна</span></Action>}
          {page === 'equipment' && <Action icon="slots" className="GraphiteTitleTool"
            name="Слоты и руки" aria-expanded={slotsOpen} onClick={toggleSlots}><span>Слоты</span></Action>}
          {(active === 'markings' || page === 'equipment' || page === 'settings' || pipette.props['aria-pressed']) && pipette}
        </div>
        {drawing && <button className="GraphiteInk" type="button" onClick={returnToDrawing}>
          Сначала завершите рисунок или отбросьте изменения
        </button>}
        {data.traitsValid === false && <Action className="is-danger" onClick={() => select('traits')}>
          Проверьте черты перед сохранением</Action>}
        <div ref={body} className="GraphiteScroll" data-page={page}
          onBlur={event => {
            if (event.target.matches('textarea,input[type=range]')) act('draft-end');
          }}
          onPointerDownCapture={event => {
            if (event.target.matches('.GraphiteRange')) act('draft-end');
          }}
          onScroll={event => { positions.current[page] = event.currentTarget.scrollTop; }}>
        {active === 'markings' && <nav className="GraphiteSub" aria-label="Внешность">
          {Object.entries(sections).map(([id, name]) => <Action key={id} aria-current={page === id ? 'page' : undefined}
            onClick={() => select('markings', id)}>{name}</Action>)}
        </nav>}
          {children}
        </div>
      </main>
      {slotsOpen && <Slots key={data.draftId} data={data} act={act} panel={slotPanel} close={close} equipment={() => select('equipment')} />}
    </div>
    {modal && <Modal key={modal} title={titles[modal]} close={close} review={modal === 'review'}>
      {modal === 'review' && <Comparison data={data} act={act} targets={targets} save={save} />}
      {modal === 'jobs' && <>
        <p>Если ни одна из выбранных профессий недоступна при старте раунда</p>
        {['Остаться в лобби', 'Выбрать запасную профессию'].map((name, value) =>
          <Action key={value} aria-pressed={Number(data.unavailable) === value}
            icon={Number(data.unavailable) === value ? 'check' : undefined}
            onClick={() => send('unavailable', { value })}>{name}</Action>)}
      </>}
      {modal === 'people' && <Switcher data={data} act={act} open={open} close={close} created={created} create={create} />}
      {modal === 'switch' && <>
        <p>{data.name} · Переход к персонажу {pending.name}</p>
        {drawing ? <p>Рисунок не завершён. Если перейти без сохранения, он будет потерян.</p>
          : <Action className="is-primary" disabled={!canSave}
            onClick={() => act('setup/select', { slot: pending.slot, resolution: 'save' })}>Сохранить</Action>}
        <Action className="is-danger" onClick={() => act('setup/select', { slot: pending.slot, resolution: 'discard' })}>Не сохранять</Action>
        <Action onClick={close}>Продолжить редактирование</Action>
      </>}
      {modal === 'stats' && <>
        <div className="GraphiteRow">
          <Action icon="back" onClick={close}>{titles[statsSource.current] || 'Назад'}</Action>
          {setup.notes && <Action icon="note" onClick={() => act('setup/notes')}>Заметки администрации</Action>}
        </div>
        <b>Общее время · {setup.overallTime}</b>
        <table><thead><tr><th>Профессия</th><th>Время</th></tr></thead>
          <tbody>{setup.playtimes.map(item => <tr key={item.name}><td>{item.name}</td><td>{item.time}</td></tr>)}</tbody>
        </table>
      </>}
      {modal === 'transfer' && <>
        <Action icon="back" onClick={() => send('import')}>Импорт</Action>
        <Action icon="swap" onClick={() => send('export')}>Экспорт</Action>
        <Action icon="user" onClick={() => send('export-image')}>Сохранить изображение</Action>
        <Action icon="box" onClick={() => send('open-images')}>Открыть папку с изображениями</Action>
      </>}
      {modal === 'menu' && <div className="GraphiteMenu">
        {setup && <>
          <Action icon="user" onClick={() => open('people')}>Персонажи</Action>
          <Action icon="plus" disabled={!setup.canCreate} onClick={create}>Создать персонажа</Action>
          <Action icon="stats" onClick={() => open('stats')}>Статистика</Action>
          {setup.notes && <Action icon="note" onClick={() => act('setup/notes')}>Заметки администрации</Action>}
          <Action icon="note" onClick={() => send('setup/rules')}>Правила</Action>
        </>}
        <Action icon="swap" onClick={() => open('transfer')}>Импорт и экспорт</Action>
        <Action icon="settings" onClick={() => { close(); select('settings'); }}>Настройки</Action>
        <Action icon="expand" onClick={toggleSize}>{data.maximized ? 'Свернуть' : 'Развернуть'}</Action>
        <Action icon="reset" disabled={drawing || !data.canUndo} onClick={undoDraft}>Отменить последнее изменение</Action>
        <Action icon="reset" disabled={drawing || !data.canRedo} onClick={redoDraft}>Вернуть изменение</Action>
        <Action icon="reset" className="is-danger" disabled={!data.dirty || data.editorBusy}
          onClick={() => send('reset')}>Сбросить все правки</Action>
      </div>}
    </Modal>}
  </>;
};
