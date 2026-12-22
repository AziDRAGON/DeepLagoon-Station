const paths = {
  user: 'M8 7a4 4 0 1 1 8 0 4 4 0 0 1-8 0M4 21v-2a6 6 0 0 1 6-6h4a6 6 0 0 1 6 6v2Z',
  style: 'M6 9a6 7 0 1 1 12 0 6 7 0 1 1-12 0ZM12 16v6M9 22h6M10 6l-1 2',
  lagoon: 'M20 6A10 10 0 1 0 22 12M3 11Q8 7 12 10T22 9M3 15Q8 11 12 14T21 13M6 18Q9 16 12 18T18 18M12 2v5M9.5 4.5h5',
  voice: 'M3 9v6M7.5 5v14M12 2v20M16.5 7v10M21 10v4',
  note: 'M5 2h10l4 4v16H5ZM14 2v6h5M9 12h6M9 16h4',
  case: 'M3 7h18v13H3ZM8 7V4h8v3M3 12q9 3 18 0M12 12v4',
  trait: 'M12 2l8.7 5v10L12 22l-8.7-5V7ZM5 12h4l2-4 3 8 2-4h3',
  corp: 'M3 21V5l11-3v19M14 9h7v12M1 21h22M7 8h3m-3 4h3m-3 4h3m7-3h1m-1 4h1',
  bag: 'M4 21V10a7 7 0 0 1 7-7h2a7 7 0 0 1 7 7v11ZM8 21v-8h8v8M9 3V1h6v2M4 10h16M8 16h8',
  box: 'M2 7l10-5 10 5v10l-10 5-10-5ZM2 7l10 5 10-5M12 12v10M7 4.5l10 5V13',
  slots: 'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
  settings: 'M3 6h4m4 0h10M3 12h10m4 0h4M3 18h6m4 0h8M7 4h4v4H7ZM13 10h4v4h-4ZM9 16h4v4H9Z',
  stats: 'M3 20h18M6 16v-6m6 6V4m6 12V8',
  plus: 'M12 5v14M5 12h14',
  check: 'M4 12l5 5L20 6',
  cross: 'M5 5l14 14M19 5L5 19',
  down: 'M6 9l6 6 6-6',
  back: 'M19 12H5m7-7-7 7 7 7',
  reset: 'M4 10a8.5 8.5 0 1 1 .8 7M4 4v6h6',
  left: 'M14 5l-7 7 7 7',
  right: 'M10 5l7 7-7 7',
  search: 'M3 10a7 7 0 1 1 14 0 7 7 0 1 1-14 0M15 15l6 6',
  eye: 'M2 12Q12 -3 22 12Q12 27 2 12ZM9 12a3 3 0 1 1 6 0 3 3 0 1 1-6 0',
  expand: 'M3 9V3h6m6 0h6v6M3 15v6h6m6 0h6v-6',
  shirt: 'M8 3 2 7l3 5 2-1v10h10V11l2 1 3-5-6-4a4 4 0 0 1-8 0Z',
  bg: 'M3 3h18v18H3ZM3 17l5-5 3 3 5-6 5 6M7 7h1v1H7Z',
  dice: 'M6 3H18Q21 3 21 6V18Q21 21 18 21H6Q3 21 3 18V6Q3 3 6 3ZM7 7h.5m9 0h.5M12 12h.5M7 17h.5m9 0h.5',
  save: 'M4 3h12l4 4v14H4ZM8 3v6h8V3M8 21v-8h8v8',
  info: 'M2 12a10 10 0 1 1 20 0 10 10 0 1 1-20 0M12 11v6M12 7v.5',
  trash: 'M3 6h18M6 6l1 15h10l1-15M9 6V3h6v3m-5 4v7m4-7v7',
  paint: 'M15 3a9 9 0 1 0-5 18q3 0 2-3t3-3q9 0 6-7-2-4-6-5ZM7 12h.5m1-4h.5m4-1h.5m3 3h.5',
  drop: 'M14 6l3-3q4-1 4 4l-3 3m-7-5 8 8m-7-6L3 16v5h5l9-9',
  swap: 'M3 7h17l-4-4M21 17H4l4 4',
  play: 'M6 4v16l14-8Z',
  zoom: 'M3 10a7 7 0 1 1 14 0 7 7 0 1 1-14 0M15 15l6 6M7 10h6m-3-3v6',
  more: 'M4 12h.5m7 0h.5m7 0h.5',
  edit: 'M4 15 16 3l5 5L9 20l-6 1ZM13 6l5 5',
  compare: 'M12 2v20M9 5H3v14h6m6 0h6V5h-6M6 12h3m6 0h3',
};

export const SymbolIcon = ({ icon }) => icon && <svg aria-hidden="true" focusable="false"
  className="GraphiteIcon" viewBox="0 0 24 24" fill="none" stroke="currentColor"
  strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round"><path d={paths[icon]} /></svg>;

export const Action = ({ icon, name, children, className = '', ...props }) =>
  <button type="button" className={('GraphiteAction ' + (children ? '' : 'is-square ') + className).trim()}
    title={name} aria-label={name} {...props}>
    <SymbolIcon icon={icon} />{children}
  </button>;
