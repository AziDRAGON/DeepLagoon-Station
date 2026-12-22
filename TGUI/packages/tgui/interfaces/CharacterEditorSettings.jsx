import { Action } from './character/Controls';
import { Button, Dropdown, Section } from '../components';
import { ColorSquare } from '../components/PlayerColorPicker';
import { CHAT_BG_ANIMATIONS, FONTS, TEXT_GLOW_OPTIONS } from '../../tgui-panel/settings/constants';

export const editorAppearanceDefaults = {
  theme: 'dark', fontFamily: 'Default', fontSize: 15, lineHeight: 1.2,
  fontWeight: 400, letterSpacing: 0, borderRadius: 2, chatBgAnimation: 'none',
  chatBgAnimOpacity: 0.5, chatBgColor: '', chatTextColor: '', chatAccentColor: '',
  textGlow: 'none', textGlowColor: '', smoothScroll: false, hoverEffect: false,
};

const themes = [
  ['dark', 'Графит'], ['lagoon', 'Лагуна'], ['steel', 'Сталь'],
  ['amber', 'Янтарь'], ['light', 'Светлая'], ['default', 'Стандартная'],
];

export const editorAppearance = appearance => {
  const settings = { ...editorAppearanceDefaults, ...appearance };
  const light = ['default', 'light'].includes(settings.theme);
  const [panel, surface, accentColor, ink] = {
    light: ['#f6f7fa', '#ffffff', '#245582', '#15243a'],
    lagoon: ['#101a21', '#192a35', '#78e6c1', '#e6eff1'],
    steel: ['#141d2a', '#203146', '#9dd6ff', '#edf5ff'],
    amber: ['#211c16', '#342c22', '#ffcf88', '#fff3de'],
    dark: ['#18191b', '#222426', '#82dfb7', '#eeefed'],
  }[settings.theme] || ['#eeeef1', '#fdfdfe', '#176042', '#171c24'];
  const accent = settings.chatAccentColor || accentColor;
  const glow = settings.textGlowColor || accent;
  return {
    fontFamily: settings.fontFamily === 'Default' ? '"Segoe UI", Tahoma, sans-serif' : `${settings.fontFamily}, sans-serif`,
    fontSize: settings.fontSize + 'px', lineHeight: settings.lineHeight,
    fontWeight: settings.fontWeight, letterSpacing: settings.letterSpacing + 'px',
    textShadow: settings.textGlow === 'none' ? 'none' : `0 0 ${settings.textGlow === 'strong' ? 8 : 3}px ${glow}`,
    '--editor-radius': settings.borderRadius + 'px', '--editor-accent': accent,
    '--editor-control-bg': surface,
    '--editor-control-text': settings.chatTextColor || ink,
    '--editor-panel': settings.chatBgColor || panel,
    '--player-surface': surface,
    backgroundColor: settings.chatBgColor || panel,
    color: settings.chatTextColor || ink,
    colorScheme: light ? 'light' : 'dark',
  };
};

export const CharacterEditorSettings = ({ settings: values, act }) => {
  const settings = { ...editorAppearanceDefaults, ...values };
  const colors = editorAppearance(settings);
  const change = (field, value) => act('appearance-setting', { field, value: String(value) });
  const field = (label, children) => <label className="CharacterEditor__field"><span>{label}</span>{children}</label>;
  const select = (label, key, options) => field(label, <Dropdown selected={settings[key]}
    options={options.map(option => typeof option === 'string' ? { value: option, displayText: option } : { value: option.id, displayText: option.name })}
    width="100%" onSelected={value => change(key, value)} />);
  const number = (label, key, min, max, step) => field(label, <input type="number" aria-label={label}
    min={min} max={max} step={step} value={settings[key]} onChange={event => {
      if (event.target.value !== '') change(key, Number(event.target.value));
    }} />);
  return <>
    <Section title="Оформление редактора"><p>Настройки сохраняются на этом компьютере и применяются только к редактору персонажа.</p>
      <div className="GraphiteRow GraphitePresets" role="group" aria-label="Тема">
        {themes.map(([id, label]) => {
          const palette = editorAppearance({ theme: id });
          return <Action key={id} aria-pressed={settings.theme === id} onClick={() => change('theme', id)}>
            <span style={{ backgroundColor: palette.backgroundColor, borderColor: palette['--editor-accent'] }} />
            {label}
          </Action>;
        })}
      </div>
      <div className="GraphiteRow GraphitePresets" role="group" aria-label="Размер текста">
        {['Компактный', 'Обычный', 'Крупный'].map((label, index) => {
          const size = 13 + index * 2;
          return <Action key={size} aria-pressed={settings.fontSize === size}
            onClick={() => change('fontSize', size)}>{label}</Action>;
        })}
      </div>
      <div className="CharacterEditor__grid">
        {select('Шрифт', 'fontFamily', FONTS)}
        {number('Размер шрифта', 'fontSize', 8, 32, 1)}
        {number('Межстрочный интервал', 'lineHeight', 1, 3, 0.1)}
        {number('Насыщенность шрифта', 'fontWeight', 100, 900, 100)}
        {number('Межбуквенный интервал', 'letterSpacing', -0.5, 3, 0.1)}
        {number('Скругление углов', 'borderRadius', 0, 16, 1)}
      </div>
    </Section>
    <Section title="Фон и цвета"><div className="CharacterEditor__grid">
      {select('Анимация фона', 'chatBgAnimation', CHAT_BG_ANIMATIONS)}
      {settings.chatBgAnimation !== 'none' && number('Яркость фона', 'chatBgAnimOpacity', 0.05, 1, 0.05)}
      {select('Свечение текста', 'textGlow', TEXT_GLOW_OPTIONS)}
      {[['chatBgColor', 'Цвет фона', colors.backgroundColor], ['chatTextColor', 'Цвет текста', colors.color], ['chatAccentColor', 'Цвет акцента', colors['--editor-accent']],
        ...(settings.textGlow !== 'none' ? [['textGlowColor', 'Цвет свечения', colors['--editor-accent']]] : [])].map(([key, label, fallback]) =>
        <div key={key} className="CharacterEditor__colorLine"><ColorSquare label={label} value={settings[key] || fallback} onChange={value => change(key, value.startsWith('#') ? value : '#' + value)} />
          <Button onClick={() => change(key, '')}>Сбросить</Button></div>)}
    </div></Section>
    <Section title="Поведение интерфейса">
      <Button.Checkbox checked={settings.smoothScroll} onClick={() => change('smoothScroll', !settings.smoothScroll)}>Плавная прокрутка</Button.Checkbox>
      <Button.Checkbox checked={settings.hoverEffect} onClick={() => change('hoverEffect', !settings.hoverEffect)}>Подсветка при наведении</Button.Checkbox>
    </Section>
    <Button icon="undo" onClick={() => act('appearance-reset')}>Сбросить настройки редактора</Button>
  </>;
};
