import { useLayoutEffect, useMemo, useRef, useState } from 'react';
import { EmbeddedSelect } from '../../components/EmbeddedSelect';
import { recoverCyrillicEl } from '../../components/recoverCyrillicEl';
import { filter as fuzzyFilter } from '../fuzzySearch';
import { Action, SymbolIcon } from './Controls';
import './Jobs.scss';

const priorities = ['Никогда', 'Низкий', 'Средний', 'Высокий'];

export const Jobs = ({ data, act, outfit }) => {
  const active = data.mode === 'jobs';
  const [filter, setFilter] = useState('');
  const [faction, setFaction] = useState(null);
  const [preferred, setPreferred] = useState(false);
  const side = useRef(null);
  const list = useRef(null);
  const scroll = useRef(new Map());
  const query = filter.trim();
  const catalog = useMemo(() => {
    if (!active) return null;
    const all = new Map();
    const departments = [];
    for (const dept of data.departments || []) {
      const entries = [];
      for (const job of dept.jobs) {
        const row = { ...job, ...data.jobState?.[job.id], department: dept.name };
        entries.push(row);
        if (!all.has(job.id)) all.set(job.id, row);
      }
      if (entries.length) departments.push({ id: dept.id, name: dept.name, entries });
    }
    const rows = [...all.values()];
    return { departments, rows, chosen: rows.filter(row => row.priority > 0) };
  }, [active, data.departments, data.jobState]);
  const group = catalog?.departments.find(item => item.id === faction)
    || (faction === null ? catalog?.departments[0] : null);
  const section = preferred ? 'preferred' : query ? 'search' : group?.id || 'all';
  const rows = useMemo(() => {
    if (!catalog) return [];
    if (!query) return preferred ? catalog.chosen : group?.entries || catalog.rows;
    return fuzzyFilter(preferred ? catalog.chosen : catalog.rows, query, row => row.name + ' ' + row.department);
  }, [catalog, group, preferred, query]);

  useLayoutEffect(() => {
    if (active) side.current?.scrollTo({ top: scroll.current.get('sidebar') || 0, behavior: 'instant' });
  }, [active]);
  useLayoutEffect(() => {
    if (active) list.current?.scrollTo({ top: query ? 0 : scroll.current.get(section) || 0, behavior: 'instant' });
  }, [active, section, query]);

  if (!catalog) return null;
  const choose = id => {
    setFaction(id);
    setFilter('');
    setPreferred(false);
  };
  const title = query ? 'Результаты поиска' : preferred ? 'Выбранные профессии' : group?.name || 'Все фракции';
  const groups = [{ id: 'all', name: 'Все фракции', entries: catalog.rows }, ...catalog.departments];
  return <section className="GraphiteJobs">
    <div className="RoleTools">
      <div className="GraphiteSearch">
        <SymbolIcon icon="search" />
        <input type="search" aria-label="Поиск профессии" placeholder="Поиск по всем фракциям"
          value={filter} onChange={event => setFilter(event.target.value)}
          onKeyDown={event => recoverCyrillicEl(event, event.nativeEvent.isComposing)} />
      </div>
      <Action icon="check" name="Только с приоритетом" aria-pressed={preferred}
        onClick={() => setPreferred(!preferred)}><span>Выбранные · {catalog.chosen.length}</span></Action>
    </div>
    <div className="RoleBook">
      <nav ref={side} aria-label="Фракции" onScroll={event => scroll.current.set('sidebar', event.currentTarget.scrollTop)}>
        <div className="GraphiteKicker">Фракции</div>
        {groups.map(item => <button type="button" key={item.id} aria-pressed={section === item.id}
          onClick={() => choose(item.id)}><span>{item.name}</span><small>{item.entries.length}</small></button>)}
      </nav>
      <EmbeddedSelect className="RolePicker" aria-label="Фракция" value={query || preferred ? 'all' : group?.id || 'all'}
        onChange={event => choose(event.target.value)}>
        {groups.map(item => <option key={item.id} value={item.id}>{item.name + ' · ' + item.entries.length}</option>)}
      </EmbeddedSelect>
      <div className="RoleBody">
        <header><b>{title}</b><small>Приоритет</small></header>
        <div className="RoleList" ref={list} onScroll={event => {
          if (!query) scroll.current.set(section, event.currentTarget.scrollTop);
        }}>
          {rows.map(job => <div key={job.id} className="RoleRow" data-priority={job.priority}>
            <button type="button" className="RoleName" title={job.description} aria-label={'Справка: ' + job.name}
              onClick={() => act('job-guide', { id: job.id })}>
              {job.icon && <img src={job.icon} alt="" width="24" height="24" />}
              <span>{job.name}
                {!job.allowed && <small className="RoleReason">{job.reason || 'Недоступно'}</small>}
                {(query || preferred || !group) && <small>{job.department}</small>}
              </span>
            </button>
            <EmbeddedSelect value={String(job.priority)} aria-label={'Приоритет: ' + job.name} disabled={!job.allowed}
              onChange={event => act('job', { id: job.id, value: Number(event.target.value) })}>
              {priorities.map((text, i) => <option key={i} value={String(i)}>{text}</option>)}
            </EmbeddedSelect>
            {job.hasCatalog && <Action name={'Снаряжение: ' + job.name} icon="shirt" onClick={() => outfit(job.id)} />}
          </div>)}
          {!rows.length && <p role="status">{preferred && !query ? 'Нет профессий с приоритетом' : 'Профессии не найдены'}</p>}
        </div>
      </div>
    </div>
  </section>;
};
