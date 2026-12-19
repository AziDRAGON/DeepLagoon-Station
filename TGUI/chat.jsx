// TGUI chat renderer, tabs, search, highlights and appearance settings.
// Game input and permission checks remain in SS14's ChatInputBox/ChatUIController.
import './packages/tgui-panel/styles/main.scss';
import './packages/tgui-panel/styles/themes/light.scss';
import './chat.scss';
import { combineReducers, useSelector } from 'common/redux';
import { useEffect, useRef, useState } from 'react';
import { playerTheme } from './packages/tgui/components/PlayerTheme';
import { Button, Section, Stack } from 'tgui/components';
import { Pane } from 'tgui/layouts';
import { createRenderer } from 'tgui/renderer';
import { configureStore } from 'tgui/store';
import { ChatPanel, ChatSearchBar, ChatTabs, chatMiddleware, chatReducer } from 'tgui-panel/chat';
import { chatRenderer } from 'tgui-panel/chat/renderer';
import { selectChat } from 'tgui-panel/chat/selectors';
import { settingsMiddleware, settingsReducer, SettingsPanel, useSettings } from 'tgui-panel/settings';
import { flushSaveToServer } from 'tgui-panel/serverState';
import { EmoteBar, emoteReducer } from './EmoteBar';

window.__tguiAppBooted__ = false;

const store = configureStore({
  reducer: combineReducers({ chat: chatReducer, settings: settingsReducer, emotes: emoteReducer, lobby: (state={},action)=>action.type==='deeplagoon/lobby-status'?action.payload:state }),
  middleware: { pre: [chatMiddleware, settingsMiddleware] },
});
const Panel = () => {
  const settings = useSettings();
  const chat = useSelector(selectChat);
  const lobby = useSelector(state=>state.lobby);
  const resize = useRef(null);
  const [dragHeight, setDragHeight] = useState(null);
  useEffect(() => {
    // The grip can unmount before it receives pointerup or lostpointercapture.
    if (settings.visible) return;
    resize.current = null;
    setDragHeight(null);
  }, [settings.visible]);
  const preferred = settings.settingsHeight;
  const settingsHeight = dragHeight ?? (Number.isFinite(preferred) && preferred >= 100 ? preferred : 260);
  const clampHeight = height => Math.max(100, Math.min(window.innerHeight - 110, height));
  const saveHeight = height => {
    if (height === preferred) return;
    settings.update({ settingsHeight: height });
    flushSaveToServer(store);
  };
  const finishResize = event => {
    const drag = resize.current;
    if (!drag || drag.id !== event.pointerId) return;
    resize.current = null;
    setDragHeight(null);
    if (event.type === 'pointerup' && drag.y !== event.clientY) {
      const height = clampHeight(drag.height + event.clientY - drag.y);
      if (height !== drag.height) saveHeight(height);
    }
  };
  const [searchOpen, setSearchOpen] = useState(false);
  return (
    <Pane className={lobby.externalStatus ? 'LobbyChat' : undefined}
      theme={lobby.externalStatus ? 'dark' : settings.theme === 'default' ? 'light' : settings.theme}>
      <Stack fill vertical>
        {lobby.server && !lobby.externalStatus && <Stack.Item><div className={'LobbyStatus Chat '+playerTheme(settings).className} style={playerTheme(settings).style}>
          <strong>{lobby.server}</strong><span>{lobby.time}</span><span>{lobby.status}</span>
        </div></Stack.Item>}
        <Stack.Item><Section fitted className="LobbyChat__toolbar"><Stack align="center">
          <Stack.Item grow><ChatTabs /></Stack.Item>
          <Stack.Item><Button icon="pen" tooltip="Написать сообщение" onClick={() => Byond.topic({ type: 'act/compose', payload: {} })} /></Stack.Item>
          <Stack.Item><Button icon="search" onClick={() => setSearchOpen(!searchOpen)} /></Stack.Item>
          <Stack.Item><Button icon="cog" onClick={() => settings.toggle()} /></Stack.Item>
        </Stack></Section></Stack.Item>
        {searchOpen && <Stack.Item><ChatSearchBar /></Stack.Item>}
        {settings.visible && <Stack.Item shrink={0}><div className="ChatSettingsResize" style={{height:settingsHeight}}>
          <div className="ChatSettingsResize__contents"><SettingsPanel /></div>
          <div className="ChatSettingsResize__bar">
            <div className="ChatSettingsResize__grip" role="separator" aria-label="Высота настроек" aria-orientation="horizontal" tabIndex={0}
              title="Потяните, чтобы изменить высоту"
              onPointerDown={event => {
                if (event.button !== 0 || resize.current) return;
                resize.current = { id: event.pointerId, y: event.clientY, height: event.currentTarget.closest('.ChatSettingsResize').offsetHeight };
                event.currentTarget.setPointerCapture(event.pointerId);
              }}
              onPointerMove={event => {
                const drag = resize.current;
                if (drag?.id === event.pointerId) setDragHeight(clampHeight(drag.height + event.clientY - drag.y));
              }}
              onPointerUp={finishResize} onPointerCancel={finishResize} onLostPointerCapture={finishResize}
              onKeyDown={event => {
                if (event.key !== 'ArrowUp' && event.key !== 'ArrowDown') return;
                event.preventDefault();
                const height = event.currentTarget.closest('.ChatSettingsResize').offsetHeight;
                settings.update({ settingsHeight: clampHeight(height + (event.key === 'ArrowDown' ? 20 : -20)) });
              }} />
            <button type="button" className="ChatSettingsResize__reset" title="Вернуть исходную высоту настроек"
              aria-label="Вернуть исходную высоту настроек" onClick={() => saveHeight(260)}>↺</button>
          </div>
        </div></Stack.Item>}
        <Stack.Item><EmoteBar /></Stack.Item>
        <Stack.Item grow><Section fill fitted position="relative">
          <Pane.Content scrollable><ChatPanel lineHeight={settings.lineHeight} /></Pane.Content>
        </Section></Stack.Item>
        <Stack.Item><Button className="LobbyChat__scroll" fluid onClick={() => chatRenderer.scrollToBottom?.()}>↓</Button></Stack.Item>
      </Stack>
    </Pane>
  );
};
const render = createRenderer(() => <Panel />);
const receive = message => {
  const parsed = Byond.parseJson(message);
  if (parsed.type === 'deeplagoon/chat-reset') {
    // A full reload clears both messages and renderer state, including erased messages.
    window.location.reload();
    return;
  }
  store.dispatch(parsed);
};
window.update = receive;
store.subscribe(render);
store.dispatch({ type: 'update', payload: { config: {
  interface: 'Chat', status: 2, window: { key: 'deeplagoon-chat', fancy: false },
}, data: {} } });
while (window.__updateQueue__.length) receive(window.__updateQueue__.shift());
render();
window.__tguiAppBooted__ = true;
