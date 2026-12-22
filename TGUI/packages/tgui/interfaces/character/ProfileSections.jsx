import { memo, useEffect, useRef, useState } from 'react';
import { CharacterText } from '../../components/CharacterText';
import { CharacterTextEditor } from '../../components/CharacterTextEditor';
import { recoverCyrillicEl } from '../../components/recoverCyrillicEl';
import { CharacterHeadshots } from '../CharacterHeadshots';
import { Action, SymbolIcon } from './Controls';

const normalize = text => text.trim().toLowerCase().replace(/ё/g, 'е');
const matches = (item, needle) => !needle || normalize(item.name + ' ' + item.id).includes(needle);

const Search = ({ label, value, change, count }) => {
  const field = useRef(null);
  return <div className="GraphiteSearch">
    <SymbolIcon icon="search" />
    <input ref={field} type="search" aria-label={label} placeholder={label} value={value}
      onKeyDown={event => recoverCyrillicEl(event, event.nativeEvent.isComposing)}
      onChange={event => change(event.target.value)} />
    <small role="status" aria-label="Найдено">{count}</small>
    {value && <Action name="Очистить поиск" icon="cross" onClick={() => {
      change('');
      field.current.focus();
    }} />}
  </div>;
};

// Pitch, speed and pause updates don't change the voice list.
export const VoiceChoices = memo(({ voiceId, timbreLabel, preview, search, useSpecies, voices, act, query, setQuery }) => {
  const needle = normalize(query);
  const selected = voices.find(voice => voice.id === voiceId);
  const visible = voices.filter(voice => matches(voice, needle));
  const list = useRef(null);
  return <>
    <div className="GraphiteRow GraphiteCurrentVoice">
      {!useSpecies && <span>{timbreLabel} · <b>{selected?.name || voiceId}</b></span>}
      <Action icon="play" onClick={() => act('speech-bark-preview')}>{preview}</Action>
    </div>
    {!useSpecies && <>
      <Search label={search} value={query} count={visible.length} change={value => {
        setQuery(value);
        list.current.scrollTop = 0;
      }} />
      <div className="GraphiteVoices" ref={list} role="group" aria-label={timbreLabel}>
        {visible.length ? visible.map(voice => <Action key={voice.id}
          aria-pressed={voice.id === voiceId}
          onClick={() => {
            if (voice.id !== voiceId) act('speech-bark-select', { value: voice.id });
          }}>
          <span>{voice.name}</span>
          {voice.id === voiceId && <SymbolIcon icon="check" />}
        </Action>) : <span role="status">Голоса не найдены</span>}
      </div>
    </>}
  </>;
});

export const Companies = ({ data, act, query, setQuery }) => {
  const companies = data.companyOptions || [];
  const needle = normalize(query);
  const selected = companies.find(item => item.id === data.company);
  const visible = companies.filter(item => matches(item, needle));
  const list = useRef(null);
  const [expanded, setExpanded] = useState(null);
  return <div className="GraphiteCompanies">
    <Search label="Поиск компании" value={query} count={visible.length} change={value => {
      setQuery(value);
      setExpanded(null);
      list.current.scrollTop = 0;
    }} />
    {selected && <small>Выбрана · <b>{selected.name}</b></small>}
    <div className="CharacterEditor__companies" ref={list}>
      {!visible.length && <span role="status">Компании не найдены</span>}
      {visible.map(company => {
        const chosen = company.id === data.company;
        const open = expanded === company.id;
        return <div className="GraphiteCompany" key={company.id}>
          <details open={open}>
            <summary title="Описание компании" onClick={event => {
              event.preventDefault();
              setExpanded(open ? null : company.id);
            }}>{company.name}</summary>
            {open && <>
              <div className="GraphiteCompanyText">{company.descriptionHtml || 'Описание пока не добавлено.'}</div>
              {company.image && <img src={company.image} alt={company.name} />}
              {company.wikiUrl
                ? <Action onClick={() => act('company-wiki', { value: company.id })}>Страница компании на вики</Action>
                : <small>Страница пока не добавлена.</small>}
            </>}
          </details>
          <Action aria-pressed={chosen} onClick={() => {
            if (!chosen) act('company', { value: company.id });
          }}>{chosen ? 'Выбрана' : 'Выбрать'}</Action>
        </div>;
      })}
    </div>
  </div>;
};

const modes = [
  ['flavor', 'Описание персонажа', 'Текст'],
  ['ooc', 'OOC заметки', 'OOC'],
  ['images', 'Изображения персонажа', 'Изображения'],
];

// The editor session outlives each page. Wait for the client's echo before
// dropping a local edit, including when switching to another editor tab.
export function useDescriptionDraft(data, act) {
  const [part, setPart] = useState('flavor');
  const [sent, setSent] = useState(null);
  const { draftId, flavorText = '', oocNotes = '' } = data;
  const pending = sent && sent.draftId === draftId ? sent : null;
  useEffect(() => {
    if (!sent) return;
    if (sent.draftId !== draftId) { setSent(null); return; }
    const flavor = sent.flavor === flavorText ? undefined : sent.flavor;
    const ooc = sent.ooc === oocNotes ? undefined : sent.ooc;
    if (flavor === sent.flavor && ooc === sent.ooc) return;
    setSent(flavor === undefined && ooc === undefined ? null : { draftId, flavor, ooc });
  }, [sent, draftId, flavorText, oocNotes]);
  return {
    part, setPart, editing: !!pending,
    values: { flavor: pending?.flavor ?? flavorText, ooc: pending?.ooc ?? oocNotes },
    change(id, value) {
      setSent(previous => ({ ...(previous?.draftId === draftId ? previous : null), draftId, [id]: value }));
      act(id, { value });
    },
  };
}

export const Description = ({ data, act, draft }) => {
  const [preview, setPreview] = useState(false);
  const { part, setPart, values, change } = draft;
  const current = values[part] ?? '';
  return <div className="GraphiteDescription">
    <nav className="GraphiteSub" aria-label="Раздел описания">
      {modes.map(([id, name, short]) => <Action key={id} name={name}
        aria-current={part === id ? 'page' : undefined}
        onClick={() => { setPart(id); setPreview(false); }}>{short}</Action>)}
    </nav>
    {part === 'images' ? <CharacterHeadshots data={data} act={act} /> : <>
      <div className="GraphiteRow GraphiteDescriptionActions">
        <Action icon={preview ? 'edit' : 'eye'} aria-pressed={preview}
          title={preview ? 'Вернуться к редактированию' : 'Показать этот текст с оформлением'}
          onClick={() => setPreview(!preview)}>{preview ? 'К тексту' : 'Форматирование'}</Action>
        <small>{current.length} / {data.maxFlavorLength}</small>
        <Action icon="user" title="Открыть карточку персонажа в отдельном окне"
          onClick={() => act('character-card')}>Карточка персонажа</Action>
      </div>
      {modes.slice(0, 2).map(([id, label]) => <div key={id} hidden={preview || id !== part}>
        <CharacterTextEditor label={label} value={values[id]} maxLength={data.maxFlavorLength}
          onChange={value => change(id, value)} />
      </div>)}
      {preview && <div className="CharacterText" role="region" aria-label="Текст с оформлением" tabIndex={0}>
        {current ? <CharacterText text={current} /> : 'Текст ещё не добавлен.'}
      </div>}
    </>}
  </div>;
};
