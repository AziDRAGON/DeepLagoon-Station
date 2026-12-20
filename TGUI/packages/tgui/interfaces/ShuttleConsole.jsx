import { useEffect, useRef, useState } from 'react';
import { useBackend } from '../backend';
import { ShipConsoleFrame, ConsoleKey as Key, ConsolePlate as Sticker, RadarScope } from '../components/ShipConsoleFrame';
import './ShuttleConsole.scss';
import { ShuttleHullSchematic, ShuttleHullSummary } from './ShuttleHullSchematic';
import { ShuttlePilotPanel } from './ShuttlePilotPanel';


// Text inputs own their draft until submission; the 5 Hz telemetry stream must
// never overwrite a search or speed value while the pilot is typing.
const Field = ({ label, value, onCommit, type = 'text', live = false }) => {
  const [draft, setDraft] = useState(String(value ?? ''));
  const focused = useRef(false);
  useEffect(() => { if (!focused.current) setDraft(String(value ?? '')); }, [value]);
  return <label className="ShuttleConsole__field"><span>{label}</span><input type={type} value={draft}
    onFocus={() => { focused.current = true; }}
    onChange={event => { setDraft(event.target.value); if (live) onCommit(event.target.value); }}
    onBlur={() => { focused.current = false; onCommit(draft); }}
    onKeyDown={event => { if (event.key === 'Enter') event.currentTarget.blur(); }} /></label>;
};

export const ShuttleConsole = () => {
  const { data, act } = useBackend();
  const nav = data.nav || {}, weapons = data.weapons || {}, map = data.map || {}, dock = data.dock || {};
  const shield = data.shield || {}, hull = data.hull || {};
  const mode = data.mode || 0;
  const send = (channel, id, value) => act(channel, { id, ...(value === undefined ? {} : { value: String(value) }) });
  return <ShipConsoleFrame className="ShuttleConsole" data-mode={mode}>
    <header><span className="ShuttleConsole__sticker">{nav.name || 'Консоль шаттла'}</span>
      <nav>{['Пилот / орудия', 'Карта / FTL', 'Стыковка', 'Состояние'].map((name, i) =>
        <Key key={name} selected={mode === i} onClick={() => act('mode', { value: i })}>{name}</Key>)}</nav>
      {mode === 0 ? <div className="ShuttlePilot__identity"><span><small>Код</small><b>{nav.designation || '—'}</b></span>
        <span><small>Коорд.</small><b>{nav.position || '—'}</b></span></div>
        : <Key aria-label="Закрыть" onClick={() => act('close')}>×</Key>}</header>
    {mode === 0 ? <ShuttlePilotPanel nav={nav} weapons={weapons} shield={shield} act={act} /> : <main>
    {mode === 3 ? <ShuttleHullSchematic hull={hull} /> : <RadarScope title={['Навигационный радар', 'Карта сектора', 'Стыковочный радар'][mode]}
      indicator="FIRE CONTROL" active={weapons.hasWeapons}
      statusLabel={weapons.hasWeapons ? 'Корабельные орудия обнаружены' : 'Корабельные орудия не обнаружены'}
      footer={mode === 0 ? 'Клавиши пилотирования · ЛКМ: огонь · Колесо: масштаб' : 'Выберите цель на радаре или в списке'} />}
    <aside className="ShuttleConsole__control-dock">
      {mode === 1 && <section className="ShuttleConsole__pinned-controls"><Sticker>Настройки карты</Sticker><div className="ShuttleConsole__status">{map.status}</div>
        <progress className="ShuttleConsole__progress" aria-label="Прогресс FTL" max="1" value={map.progress || 0} />
        <div className="ShuttleConsole__keys"><Key selected={map.beacons} onClick={() => send('map', 'beacons')}>Маяки</Key>
          <Key selected={map.ftl} disabled={map.disabled} onClick={() => send('map', 'ftl')}>FTL</Key>
          <Key selected={map.autopilot} disabled={map.autopilotDisabled} onClick={() => send('map', 'autopilot')}>Автопилот</Key>
          <Key disabled={map.refreshDisabled} onClick={() => send('map', 'refresh')}>Обновить</Key></div>
        {map.finishExpedition && <Key disabled={map.finishExpeditionDisabled} onClick={() => send('map', 'finishExpedition')}>
          {map.finishExpeditionLabel}</Key>}
        <Field label="Найти объект сектора" value={map.search} live onCommit={value => send('map', 'search', value)} />
      </section>}
      <div className="ShuttleConsole__sidebar-scroll">
      <details className="ShuttleConsole__terminal" open={mode !== 1}><summary className="ShuttleConsole__terminal-title">БОРТОВОЙ ТЕРМИНАЛ / TELEMETRY</summary>
        <dl>{[['Кодовый номер', nav.designation], ['Координаты', nav.position], ['Азимут', nav.azimuth], ['Линейная скорость', nav.velocity], ['Угловая скорость', nav.angular],
          ...(nav.zLevel ? [['Высота', nav.altitude], ['Вертикальная скорость', nav.vertical], ['Режим полёта', nav.travel]] : [])].map(([label, value]) =>
          <div key={label}><dt>{label}</dt><dd>{value || '—'}</dd></div>)}</dl></details>
      {mode === 1 && <section><Sticker>Объекты сектора</Sticker><div className="ShuttleConsole__weapons">{(map.destinations || []).map(target =>
          <Key key={target.id} disabled={target.disabled} onClick={() => send('map', target.id)}><span>{target.name}</span>{map.search && target.places && <small>{target.places}</small>}</Key>)}</div></section>}
      {mode === 2 && <><section><Sticker>Настройки стыковки</Sticker><div className="ShuttleConsole__keys">
        <Key selected={dock.locked} onClick={() => send('dock', 'lock')}>Блок FTL</Key>
        <Key selected={!dock.locked} onClick={() => send('dock', 'unlock')}>Разблокировать</Key>
        <Key disabled={dock.undockDisabled} onClick={() => send('dock', 'undockAll')}>Отстыковать все</Key></div></section>
        <section><Sticker>Стыковочные порты</Sticker><div className="ShuttleConsole__weapons">{(dock.ports || []).map(port =>
          <Key key={port.id} selected={port.selected} onClick={() => send('dock', port.id)}>{port.name} {port.connected ? '●' : '○'}</Key>)}</div></section></>}
      {mode === 3 && <ShuttleHullSummary hull={hull} />}
      {shield.present && <section className="ShuttleConsole__shields"><Sticker>Состояние щита</Sticker>
        <div className="ShuttleConsole__status">{!shield.powered ? 'Нет питания'
          : shield.overload > 0 ? `Перегрузка: ${Math.ceil(shield.overload)} с`
            : shield.recharging && shield.health < 1 ? 'Восстановление'
              : shield.active ? 'Щит активен' : 'Щит отключён'}</div>
        <progress className="ShuttleConsole__progress" max="1" value={shield.health || 0}
          aria-label="Прочность щита" />
        <div>{Math.round((shield.health || 0) * 100)}% · {Math.round((shield.draw || 0) / 1000)} / {Math.round((shield.maxDraw || 0) / 1000)} кВт</div>
        {/* DeepLagoon start */}
        {shield.gridBonus > 0 && <div className="ShuttleConsole__status">
          {`Запас сети: +${Math.round(shield.gridBonus * 100)}% · ${Math.round((shield.gridSurplus || 0) / 1000)} кВт свободно`}
        </div>}
        {/* DeepLagoon end */}
      </section>}
    </div></aside></main>}
  </ShipConsoleFrame>;
};
