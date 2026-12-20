import { Action } from './character/Controls';
import { EditorFrame, usePages } from './character/EditorFrame';
import { Looks } from './character/Looks';
import { Companies, Description, useDescriptionDraft, VoiceChoices } from './character/ProfileSections';
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useBackend } from '../backend';
import { recoverCyrillicEl } from '../components/recoverCyrillicEl';
import { Button, Dropdown, Section } from '../components';
import './CharacterEditor.scss';
import './character/Graphite.scss';
import './character/ProfileSections.scss';
import { ColorSquare, ColorTransferContext, EditorColorDialogProvider } from '../components/PlayerColorPicker';
import { useThrottledChange } from '../components/useThrottledChange';
import { playerTheme, TintedSprite } from '../components/PlayerTheme';
import { EquipmentBrowser, assembleEquipment } from './EquipmentBrowser';
import { Jobs } from './character/Jobs';
import { CharacterEditorSettings, editorAppearance } from './CharacterEditorSettings';
import { CharacterAppearance } from './CharacterAppearance';
import { CharacterTraits } from './CharacterTraits';
import { BlueMoonPreferences } from './BlueMoonPreferences';
import { configureNativeChatBackground, clearNativeChatBackground } from '../../tgui-panel/chat/nativeBackground';

const Field = ({ label, children }) => <label className="CharacterEditor__field"><span>{label}</span>{children}</label>;
const Select = ({ label, value, options = [], onChange, disabled }) => <Field label={label}>
  <Dropdown aria-label={label} selected={String(value ?? '')} disabled={disabled} width="100%"
    options={options.map(option => ({ value: String(option.id), displayText: option.name }))}
    onSelected={onChange} /></Field>;
const DraftInput = ({ label, value, onCommit, onDraft, type = 'text', min, max, maxLength }) => {
  const composing = useRef(false);
  const [draft, setDraft] = useState(String(value ?? ''));
  useEffect(() => setDraft(String(value ?? '')), [value]);
  const commit = event => {
    if (type === 'number' && (!draft || !event.currentTarget.validity.valid || Number(draft) === Number(value))) {
      setDraft(String(value));
      onDraft(false);
      return;
    }
    if (draft !== String(value ?? '')) onCommit(type === 'number' ? Number(draft) : draft);
  };
  return <Field label={label}><input aria-label={label} type={type} min={min} max={max} maxLength={maxLength} value={draft}
    onChange={event => {
      setDraft(event.target.value);
      onDraft(event.target.value !== String(value ?? ''));
    }} onBlur={commit}
    onCompositionStart={() => { composing.current = true; }}
    onCompositionEnd={() => { composing.current = false; }}
    onKeyDown={event => {
      if (type === 'text' && recoverCyrillicEl(event, composing.current)) return;
      if (event.key === 'Enter') event.currentTarget.blur();
    }} /></Field>;
};
const ColorEditor = ColorSquare;
const SizeSlider = ({ label, value, onChange, vertical = false, min = 0.8,
  max = 1.2, step = 0.01, disabled = false, className = 'CharacterEditor__sizeSlider' }) => {
  const [local, setLocal] = useState(value);
  const dragging = useRef(false);
  const [send, flush] = useThrottledChange(onChange);
  useEffect(() => { if (!dragging.current) setLocal(value); }, [value]);
  useEffect(() => {
    const end = () => { dragging.current = false; flush(); };
    window.addEventListener('pointerup', end);
    window.addEventListener('pointercancel', end);
    window.addEventListener('blur', end);
    return () => {
      window.removeEventListener('pointerup', end);
      window.removeEventListener('pointercancel', end);
      window.removeEventListener('blur', end);
    };
  }, [flush]);
  return <input className={className} aria-label={label} aria-orientation={vertical ? 'vertical' : 'horizontal'}
      type="range" min={min} max={max} step={step} value={local} disabled={disabled}
      onPointerDown={() => { dragging.current = true; }} onBlur={flush}
      onChange={event => { const next = Number(event.target.value); setLocal(next); send(next); }} />;
};
const SpeechBarkEditor = ({ settings, voices, act, query, setQuery }) => {
  const change = (field, value) => act('speech-bark-change', { field, value: Number(value) });
  return <div className="GraphiteSpeech">
    <label className="CharacterEditor__voiceToggle">
      <input type="checkbox" checked={!!settings.useSpecies}
        onChange={event => act('speech-bark-use-species', { value: event.target.checked })} />
      <span>{settings.useSpeciesLabel}</span>
    </label>
    <VoiceChoices voiceId={settings.voice} timbreLabel={settings.timbreLabel} preview={settings.preview}
      search={settings.search} useSpecies={settings.useSpecies} voices={voices} act={act} query={query} setQuery={setQuery} />
    {!settings.useSpecies && <>
      <div className="GraphiteSpeechParams">
        {settings.parameters.map(parameter => <label key={parameter.id} className="CharacterEditor__voiceParameter">
          <span>{parameter.label}</span>
          <SizeSlider label={parameter.label} value={parameter.value} min={parameter.min} max={parameter.max}
            step={1} className="CharacterEditor__voiceSlider"
            onChange={value => change(parameter.id, value)} />
          <span>{parameter.display}</span>
        </label>)}
      </div>
      <small>{settings.description}</small>
    </>}
    <div className="GraphiteRow">
      <Action icon="dice" disabled={settings.useSpecies} onClick={() => act('speech-bark-random')}>{settings.random}</Action>
      <Action icon="reset" onClick={() => act('speech-bark-reset')}>{settings.reset}</Action>
    </div>
    <div className="CharacterEditor__bubbleSettings">
      <Select label={settings.typingLabel} value={settings.typingIndicator} options={settings.typingIndicators || []}
        onChange={value => act('speech-typing-select', { value })} />
      <Action icon="eye" onClick={() => act('speech-typing-preview')}>{settings.typingPreview}</Action>
    </div>
    {settings.canCustomizeBubble ? <div className="CharacterEditor__bubbleSettings">
      <Select label={settings.bubbleLabel} value={settings.bubbleStyle} options={settings.bubbleStyles}
        onChange={value => act('speech-bubble-select', { value })} />
      <Action icon="eye" onClick={() => act('speech-bubble-preview')}>{settings.bubblePreview}</Action>
    </div> : <small>{settings.bubbleSupporter}</small>}
  </div>;
};
const consentOptions = [{ id: '0', name: 'Запрещено' }, { id: '1', name: 'Спросить' }, { id: '2', name: 'Разрешено' }];
const BodyFeatureEditor = ({ feature, features, skinColor, act }) => {
  const set = field => value => act('body-feature', { part: feature.part, field, value });
  const testicles = features.find(part => part.part === 'testicles');
  const anus = features.find(part => part.part === 'anus');
  return <details>
    <summary>{feature.name}{feature.enabled ? ' ✓' : ''}</summary>
    <Button selected={feature.enabled} onClick={() => set('enabled')(String(!feature.enabled))}>
      {feature.enabled ? 'Добавлено' : 'Добавить'}
    </Button>
    {feature.enabled && <div className="CharacterEditor__grid">
      <Select label="Форма" value={feature.shape} options={feature.shapes} onChange={set('shape')} />
      <Select label="Размер" value={feature.size} options={feature.sizes} onChange={set('size')} disabled={feature.sizes.length < 2} />
      <Select label="Отображение" value={feature.visibility} options={[{id: '0', name: 'Скрыто'}, {id: '1', name: 'Под одеждой'}, {id: '2', name: 'Поверх одежды'}]} onChange={value => set('visibility')(Number(value))} />
      <label className="CharacterEditor__clothingFit">
        <input type="checkbox" checked={feature.showThroughClothing !== false}
          onChange={event => set('showThroughClothing')(String(event.target.checked))} /> Деформировать одежду
      </label>
      <div className="CharacterEditor__bodyColor" role="group" aria-label={'Цвет: ' + feature.name}>
        <div className="CharacterEditor__bodyColorControls">
          <Button role="button" aria-pressed={feature.matchSkin} selected={feature.matchSkin}
            onClick={() => set('matchSkin')(String(!feature.matchSkin))}>Цвет кожи</Button>
          <ColorEditor label="Цвет части" value={feature.matchSkin ? skinColor : feature.color} disabled={feature.matchSkin}
            lockReason="Сначала отключите «Цвет кожи», чтобы выбрать свой цвет." onChange={set('color')} />
        </div>
        {feature.matchSkin && <small>Сначала отключите «Цвет кожи», чтобы выбрать свой цвет.</small>}
      </div>
      {feature.part === 'breasts' && <>
        <Button selected={feature.secondaryEnabled} disabled={!feature.secondaryAvailable} onClick={() => set('secondaryEnabled')(String(!feature.secondaryEnabled))}>Цветные соски</Button>
        {feature.secondaryEnabled && <ColorEditor label="Цвет сосков" value={feature.secondaryColor} disabled={!feature.secondaryAvailable} onChange={set('secondaryColor')} />}
        {!feature.secondaryAvailable && <small>Второй цвет доступен для обычной формы груди.</small>}
      </>}
    </div>}
    {feature.part === 'vagina' && <Button selected={feature.womb} onClick={() => set('womb')(String(!feature.womb))}>
      Матка: {feature.womb ? 'есть' : 'нет'}
    </Button>}
    {feature.part === 'butt' && <Button selected={feature.anus} onClick={() => set('anus')(String(!feature.anus))}>
      Анус: {feature.anus ? 'есть' : 'нет'}
    </Button>}
    {feature.part === 'butt' && feature.anus && anus && <label className="CharacterEditor__clothingFit">
      <input type="checkbox" checked={anus.showThroughClothing !== false}
        onChange={event => act('body-feature', { part: 'anus', field: 'showThroughClothing', value: String(event.target.checked) })} /> Анус: Деформировать одежду
    </label>}
    {feature.part === 'penis' && testicles && <BodyFeatureEditor feature={testicles} features={features} skinColor={skinColor} act={act} />}
  </details>;
};

export const CharacterEditor = () => {
  const { data, act, config } = useBackend();
  // A transport retry or a throttled input may outlive this particular opening.
  const send = useCallback((action, payload) => act(action, { ...payload, _editor: config.presentation }),
    [act, config.presentation]);
  return <EditorSession key={data.setup?.selected ?? 'none'} data={data} act={send} />;
};

const EditorSession = ({ data, act }) => {
  const [unfinished, setUnfinished] = useState(false);
  const nav = usePages(data, act);
  const { page } = nav;
  const drawing = page === 'tattoos' && unfinished;
  useEffect(() => {
    if (page !== 'tattoos') setUnfinished(false);
  }, [page]);
  useLayoutEffect(() => {
    if (data.mode === 'markings') act('draft-drawing', { value: String(drawing), draftId: data.draftId });
  }, [data.mode, data.draftId, drawing]);
  const [looks, setLooks] = useState({});
  const [editingName, setEditingName] = useState(false);
  const [editingAge, setEditingAge] = useState(false);
  const [editingSpecies, setEditingSpecies] = useState(false);
  const editingField = editingName || editingAge || editingSpecies;
  useEffect(() => setEditingName(false), [data.draftId, data.name, page]);
  useEffect(() => setEditingAge(false), [data.draftId, data.age, page]);
  useEffect(() => setEditingSpecies(false), [data.draftId, data.customSpeciesName, page]);
  const backgroundRoot = useRef(null);
  const activeBackground = useRef(null);
  const appearance = data.appearance || {};
  useEffect(() => {
    if (data.available && backgroundRoot.current) {
      activeBackground.current = backgroundRoot.current;
      configureNativeChatBackground(backgroundRoot.current, backgroundRoot.current,
        appearance.chatBgAnimation, appearance.chatBgAnimOpacity);
    } else {
      clearNativeChatBackground(activeBackground.current);
      activeBackground.current = null;
    }
  }, [data.available, appearance.chatBgAnimation, appearance.chatBgAnimOpacity,
    appearance.chatBgColor, appearance.theme]);
  useEffect(() => {
    return () => clearNativeChatBackground(activeBackground.current);
  }, []);
  const equipmentCache = useRef(null);
  if (data.mode === 'equipment' && data.equipment) {
    equipmentCache.current = assembleEquipment(data, equipmentCache.current);
  }
  const equipmentAction = useCallback((action, payload) => act('equipment/' + action, payload), [act]);
  const [specialTarget, setSpecialTarget] = useState(null);
  const [traitTarget, setTraitTarget] = useState(null);
  const [roleTarget, setRoleTarget] = useState(null);
  const traitTab = data.tabs?.find(tab => tab.mode === 'traits')?.id;
  const showTrait = useCallback(id => {
    if (traitTab == null) return;
    setTraitTarget({ id });
    act('select-tab', { value: traitTab });
  }, [act, traitTab]);
  const [voiceQuery, setVoiceQuery] = useState('');
  const [companyQuery, setCompanyQuery] = useState('');
  const description = useDescriptionDraft(data, act);
  const [colorTransfer, setColorTransfer] = useState({ phase: 'off', color: null });
  useEffect(() => {
    const cancel = event => {
      if (event.key === 'Escape') setColorTransfer(current => ({ ...current, phase: 'off' }));
    };
    document.addEventListener('keydown', cancel);
    return () => document.removeEventListener('keydown', cancel);
  }, []);
  useEffect(() => setColorTransfer({ phase: 'off', color: null }), [data.available, data.setup?.selected]);
  const transfer = {
    ...colorTransfer,
    useSquare: (value, onChange) => {
      if (colorTransfer.phase === 'pick') setColorTransfer({ phase: 'apply', color: value });
      else if (colorTransfer.phase === 'apply') {
        onChange(colorTransfer.color);
        setColorTransfer(current => ({ ...current, phase: 'off' }));
      }
    },
  };
  const pipetteHint = colorTransfer.phase === 'pick' ? 'Нажмите квадрат, цвет которого нужно скопировать. Esc — отмена.'
    : colorTransfer.phase === 'apply' ? 'Перейдите на нужную вкладку и нажмите квадрат, в который нужно вставить цвет. Esc — отмена.'
    : 'Пипетка: скопировать цвет одного квадрата в другой, в том числе на другой вкладке.';
  const change = action => value => act(action, { value });
  if (!data.available) return <div className="CharacterEditor">
    {data.setup && <Button icon="times" onClick={() => act('setup/close')}>Закрыть</Button>}
    <Section title="Персонажи">
      <p>Выберите персонажа.</p>
      {data.setup?.characters?.map(profile => <Button key={profile.slot}
        onClick={() => act('setup/select', { slot: profile.slot })}>{profile.name}</Button>)}
      {data.setup?.canCreate && <Button onClick={() => act('setup/create')}>Создать персонажа</Button>}
    </Section>
  </div>;
  const theme = playerTheme(appearance);
  return <EditorColorDialogProvider data={data} act={act}><ColorTransferContext.Provider value={transfer}><div ref={backgroundRoot} className={'CharacterEditor Graphite Chat ' + theme.className + ' CharacterEditor--' + data.mode +
    (appearance.smoothScroll ? ' CharacterEditor--smooth' : '') + (appearance.hoverEffect ? ' CharacterEditor--hover' : '')}
    style={{ ...theme.style, ...editorAppearance(appearance) }}>
    <EditorFrame data={data} act={act} nav={nav} editingField={editingField || description.editing} drawing={drawing}
      pipette={
        <Action className="GraphiteTitleTool" icon="drop" aria-pressed={colorTransfer.phase !== 'off'} name={pipetteHint}
          onClick={() => setColorTransfer(current => ({ ...current, phase: current.phase === 'off' ? 'pick' : 'off' }))}>
          {colorTransfer.color && <span className="CharacterEditor__pipetteColor" style={{ backgroundColor: colorTransfer.color }} />}
          <span className="CharacterEditor__pipetteLabel" aria-live="polite">{colorTransfer.phase === 'pick' ? 'Взять цвет' : colorTransfer.phase === 'apply' ? 'Вставить цвет' : 'Пипетка'}</span>
        </Action>
      }>
    {data.mode === 'settings' && <CharacterEditorSettings settings={appearance} act={act} />}
    {data.mode === 'voice' && data.speechBarks && <SpeechBarkEditor query={voiceQuery} setQuery={setVoiceQuery} settings={data.speechBarks} voices={data.speechBarkVoices || []} act={act} />}
    {(page === 'hair' || page === 'face') && <Looks key={page} data={data} act={act}
      beard={page === 'face'} state={looks[page]}
      update={value => setLooks(previous => ({ ...previous, [page]: value }))} />}
    {page === 'appearance' && <div className="GraphiteBasic">
      <div className="CharacterEditor__nameRow">
        <DraftInput onDraft={setEditingName} maxLength={data.maxNameLength} label="Имя персонажа" value={data.name} onCommit={change('name')} />
        <Action name="Случайное имя" icon="dice" onClick={() => act('random-name')} />
      </div>
      <div className="CharacterEditor__grid">
        <div className="CharacterEditor__speciesRow"><Select label="Раса" value={data.species} options={data.speciesOptions} onChange={change('species')} />
          <Button role="button" className="CharacterEditor__speciesGuide" icon="book" aria-label="Справка о расе" tooltip="Справка о расе" onClick={() => act('species-guide')}><span>Справка о расе</span></Button></div>
        <DraftInput onDraft={setEditingSpecies} label="Кастомное название расы" value={data.customSpeciesName} maxLength={data.maxCustomSpeciesNameLength} onCommit={change('custom-species-name')} />
        <Select label="Пол" value={data.sex} options={data.sexOptions} onChange={change('sex')} />
        <Select label="Местоимения" value={data.gender} options={data.genderOptions} onChange={change('gender')} />
        <DraftInput onDraft={setEditingAge} label="Возраст" type="number" min={data.minAge} max={data.maxAge} value={data.age} onCommit={change('age')} />
        <Select label={data.spawnLabel} value={data.spawn} options={data.spawnOptions} onChange={change('spawn')} />
      </div>
      {data.spawnHint && <small>{data.spawnHint}</small>}
      <details>
        <summary>Взаимодействия и согласие</summary>
        <div className="CharacterEditor__grid">
          <Select label="Эротические взаимодействия" value={data.erp} options={consentOptions} onChange={change('erp')} />
          <Select label="Взаимодействия без согласия" value={data.noncon} options={consentOptions} onChange={change('noncon')} />
          <Select label="Vore" value={data.vore} options={consentOptions} onChange={change('vore')} />
        </div>
      </details>
      <details className="CharacterEditor__physiology"><summary>Возбуждение, жидкости и физиология</summary>
        <BlueMoonPreferences options={data.physiology} act={act} />
      </details>
      <div className="GraphiteRow">
        <Action icon="dice" onClick={() => act('random-all')}>Случайный персонаж</Action>
        <Action icon="back" onClick={() => act('import')}>Импорт</Action>
        <Action icon="swap" onClick={() => act('export')}>Экспорт</Action>
      </div>
    </div>}
    {page === 'body' && <>
      <div className="GraphiteSize">
        {[['height', 'Рост'], ['width', 'Ширина']].map(([key, label]) =>
          <label key={key}><span>{label} · {Math.round(data[key] * 100)}%</span>
            <SizeSlider label={label} value={data[key]} onChange={change(key)} className="GraphiteRange" />
          </label>)}
      </div>
      {data.canUsePlantigradeLegs && <label className="CharacterEditor__legShape">
        <input type="checkbox" checked={!!data.plantigradeLegs}
          onChange={event => change('plantigrade-legs')(event.target.checked)} /> Прямые ноги
      </label>}
      <ColorEditor label="Цвет кожи" value={data.skinColor} onChange={change('skin-color')} />
      <details className="CharacterEditor__bodyFeatures">
        <summary>Части тела</summary>
        <small>Настройки независимы от пола. Размер выбирает спрайт. Изменения сохраняются кнопкой «Сохранить».</small>
        {(data.bodyFeatures || []).filter(feature => !['anus', 'testicles'].includes(feature.part)).map(feature =>
          <BodyFeatureEditor key={feature.part} feature={feature} features={data.bodyFeatures} skinColor={data.skinColor} act={act} />)}
      </details>
      <label className="CharacterEditor__legShape"><input type="checkbox" checked={!!data.customBloodColor}
        onChange={event => change('blood-color-enabled')(event.target.checked)} /> Свой цвет крови</label>
      {data.customBloodColor && <ColorEditor label="Цвет крови" value={data.bloodColor} onChange={change('blood-color')} />}
    </>}
    <Jobs data={data} act={act} outfit={id => {
      setRoleTarget({ id });
      act('equipment/job', { value: id, open: 'true' });
    }} />
    <div className="GraphiteTraitPane" hidden={data.mode !== 'traits'}>
      <CharacterTraits data={data} act={act} target={traitTarget} openGear={() => {
        setSpecialTarget({});
        nav.select('equipment');
      }} />
    </div>
    {data.mode === 'saved' && <Section title="Сохранённые предметы"><div className="CharacterEditor__tiles">{(data.savedItems||[]).map((item,i)=><div key={i}><div className="CharacterEditor__sprite">{item.images.map((image,j)=><TintedSprite key={j} image={image.url} color={image.color} />)}</div>{item.name}</div>)}</div></Section>}
    {equipmentCache.current && <div className="GraphiteEquipmentPane" hidden={data.mode !== 'equipment'}>
      <EquipmentBrowser data={equipmentCache.current} backpack={data.backpack}
        characterSlot={data.setup?.selected} roleTarget={roleTarget} specialTarget={specialTarget}
        showTrait={showTrait} openJobs={() => nav.select('jobs')} active={data.mode === 'equipment'}
        act={equipmentAction} />
    </div>}
    {data.mode === 'flavor' && <Description key={data.draftId} data={data} act={act} draft={description} />}
    {data.mode === 'markings' && <CharacterAppearance data={data} act={act} tattoos={page === 'tattoos'} onUnfinished={setUnfinished} unfinished={drawing} />}
    {data.mode === 'company' && <Companies data={data} act={act} query={companyQuery} setQuery={setCompanyQuery} />}
    </EditorFrame>
  </div></ColorTransferContext.Provider></EditorColorDialogProvider>;
};
