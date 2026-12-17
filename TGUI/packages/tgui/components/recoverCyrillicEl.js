// The official WebView truncates U+041B's Char key code to Escape and
// drops it before keypress/input. Its keydown still carries the letter.
export const recoverCyrillicEl = (event, composing) => {
  if (event.key !== 'Л' || event.ctrlKey || event.altKey || event.metaKey
      || composing || event.nativeEvent.isComposing) return false;

  // Cancel the native insert on unaffected browsers. Keep selection,
  // maxlength, undo and React's input handling native.
  event.preventDefault();
  document.execCommand('insertText', false, event.key);
  return true;
};
