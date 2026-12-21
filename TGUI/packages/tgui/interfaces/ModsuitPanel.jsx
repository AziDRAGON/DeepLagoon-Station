import { useState } from 'react';

import { useBackend } from '../backend';
import {
  Box, Button, Collapsible, Input, LabeledList, ProgressBar, Section, Stack, Tabs,
} from '../components';
import { Layout } from '../layouts/Layout';
import { Window } from '../layouts/Window';

const partSlots = ['head', 'outerClothing', 'gloves', 'shoes'];
const statColumns = ['complexity', 'idleDraw', 'activeDraw', 'useDraw', 'cooldown'];

function EditableValue({ initialValue, label, placeholder, onApply }) {
  const [draft, setDraft] = useState(initialValue);

  return (
    <>
      <Input value={draft} placeholder={placeholder} onInput={(_, value) => setDraft(value)}
        onEnter={(_, value) => onApply(value)} />
      <Button icon="check" tooltip={label} onClick={() => onApply(draft)} />
    </>
  );
}

function LinkControls({ data, act, view }) {
  const { labels, wearable, linkName, linkNumber, frequency, canSetFrequency, call, callStatus, contacts } = data;
  if (!view) return null;

  return (
    <Box mb={1}>
      {view === 'settings' && (
        <LabeledList>
          {wearable && (
            <LabeledList.Item label="MODlink">
              <EditableValue
                key={linkName}
                initialValue={linkName === linkNumber ? '' : linkName}
                label={labels.rename}
                placeholder={linkNumber}
                onApply={value => act('Rename', { value })}
              />
            </LabeledList.Item>
          )}
          <LabeledList.Item label={labels.frequency}>
            {canSetFrequency ? (
              <EditableValue key={frequency} initialValue={String(frequency)} label={labels.tune}
                onApply={value => act('SetFrequency', { value })} />
            ) : (frequency || labels.none)}
          </LabeledList.Item>
        </LabeledList>
      )}
      {view === 'contacts' && (
        <>
          <Box mb={0.5}>{callStatus}</Box>
          {call === 'Idle' && contacts.map(contact => (
            <Button key={contact.id} icon="phone" onClick={() => act('Call', { target: contact.id })}>
              {contact.name}
            </Button>
          ))}
          {call === 'Incoming' && (
            <Button icon="phone" onClick={() => act('Accept')}>{labels.accept}</Button>
          )}
          {call !== 'Idle' && (
            <Button icon="phone-slash" onClick={() => act('End')}>
              {call === 'Incoming' ? labels.decline : labels.end}
            </Button>
          )}
        </>
      )}
    </Box>
  );
}

function Parameters({ data, act }) {
  const { labels, control, active, busy, service, wearable, wearer } = data;
  const [linkView, setLinkView] = useState('');
  const toggleLinkView = view => setLinkView(previous => previous === view ? '' : view);
  const hasCall = data.call !== 'Idle';

  return (
    <Section title={control ? labels.parameters : 'MODlink'}>
      <LabeledList>
        {control && (
          <LabeledList.Item
            label={labels.status}
            buttons={wearable && (
              <Button icon="power-off" disabled={busy || service} onClick={() => act('ToggleSuit')}>
                {active ? labels.deactivate : labels.activate}
              </Button>
            )}>
            {busy ? labels.busy : active ? labels.active : labels.idle}
          </LabeledList.Item>
        )}
        <LabeledList.Item
          label="MODlink"
          buttons={(
            <>
              <Button icon="pen" tooltip={labels.rename} selected={linkView === 'settings'}
                disabled={!wearable} onClick={() => toggleLinkView('settings')} />
              <Button icon={hasCall ? 'phone-slash' : 'phone'} selected={linkView === 'contacts'}
                disabled={!wearable} onClick={() => hasCall && data.call !== 'Incoming'
                  ? act('End') : toggleLinkView('contacts')}>
                {hasCall && data.call !== 'Incoming' ? labels.end : labels.call}
              </Button>
            </>
          )}>
          {data.linkName} / {data.frequency || labels.none}
        </LabeledList.Item>
        {(linkView || hasCall) && (
          <LabeledList.Item>
            <LinkControls data={data} act={act} view={linkView || 'contacts'} />
          </LabeledList.Item>
        )}
        {control && (
          <>
            <LabeledList.Item label={labels.wearer}>{wearer || labels.none}</LabeledList.Item>
            {wearable && (
              <LabeledList.Item label="Hardlight">
                <Button icon="palette" onClick={() => act('OpenHardlightStyle')}>{labels.hardlight}</Button>
              </LabeledList.Item>
            )}
          </>
        )}
      </LabeledList>
    </Section>
  );
}

function Hardware({ data }) {
  const { labels, name, parts, charge } = data;
  return (
    <Section title={labels.parts}>
      {charge < 0 ? <Box color="bad">{labels.empty}</Box> : (
        <ProgressBar value={charge / 100} ranges={{ good: [0.6, 1], average: [0.3, 0.6], bad: [0, 0.3] }}>
          {labels.cellCharge} {charge}%
        </ProgressBar>
      )}
      <LabeledList>
        <LabeledList.Item label={labels.control}>{name}</LabeledList.Item>
        {partSlots.map(slot => {
          const part = parts.find(entry => entry.slot === slot);
          return (
            <LabeledList.Item key={slot} label={labels[slot]}>
              {part ? (
                <Box title={part.name} color={part.deployed ? 'good' : 'label'}>
                  {part.deployed ? labels.deployed : labels.stowed}
                </Box>
              ) : labels.none}
            </LabeledList.Item>
          );
        })}
      </LabeledList>
    </Section>
  );
}

function Module({ module, data, act }) {
  const { id, active, name, usable, requiresPower, pinned, configurable, temperature } = module;
  const { labels, capacity, wearable, busy } = data;
  const send = (operation, value) => act(operation, { target: id, value });

  return (
    <Box mb={1}>
      <Collapsible title={name} marginBottom={0.25}>
        <LabeledList>
          {statColumns.map(key => (
            <LabeledList.Item key={key} label={labels[key]}>
              {key === 'complexity' ? module.complexity + '/' + capacity
                : key === 'useDraw' ? module.useCharge : module[key]}
            </LabeledList.Item>
          ))}
          {configurable && wearable && (
            <LabeledList.Item label={labels.temperature}>
              <EditableValue key={temperature} initialValue={String(temperature)} label={labels.applyTemperature}
                onApply={value => send('ConfigureModule', value)} />
            </LabeledList.Item>
          )}
        </LabeledList>
        <Box>{module.description}</Box>
      </Collapsible>
      {usable ? (
        <>
          <Button icon="bullseye" selected={active}
            disabled={requiresPower && (!wearable || !data.active || busy)}
            onClick={() => send('ToggleModule')}>
            {active ? labels.stop : labels.use}
          </Button>
          <Button icon="thumbtack" selected={pinned} disabled={pinned || !wearable}
            onClick={() => send('PinModule')}>
            {pinned ? labels.pinned : labels.pin}
          </Button>
        </>
      ) : <Box color="label">{active ? labels.active : labels.passive}</Box>}
    </Box>
  );
}

function Maintenance({ data, act }) {
  const { labels, service, modules, complexity, capacity, cell } = data;
  return (
    <>
      <Section title={labels.hardware}>
        <LabeledList>
          <LabeledList.Item label={labels.cover}>{service ? labels.open : labels.closed}</LabeledList.Item>
          <LabeledList.Item label={labels.complexity}>{complexity} / {capacity}</LabeledList.Item>
          <LabeledList.Item label={labels.cellType}>{cell || labels.empty}</LabeledList.Item>
        </LabeledList>
      </Section>
      <Section title={labels.modules}>
        {!service && <Box color="label">{labels.serviceRequired}</Box>}
        {service && modules.length === 0 && <Box>{labels.noModules}</Box>}
        {service && modules.map(module => (
          <Box key={module.id} mb={1}>
            <Box>{module.name}</Box>
            {module.removalHint ? <Box color="label">{module.removalHint}</Box> : (
              <Button icon="eject" onClick={() => act('RemoveModule', { target: module.id })}>{labels.remove}</Button>
            )}
          </Box>
        ))}
      </Section>
    </>
  );
}

export const ModsuitPanel = () => {
  const { data, act } = useBackend();
  const { labels, control, info, modules } = data;
  const [page, setPage] = useState('suitTab');
  const current = control ? page : 'suitTab';

  return (
    <Layout className="Window">
      <Window.Content>
        {data.ready && labels && (
          <Stack vertical fill>
            {control && (
              <Stack.Item>
                <Tabs fluid>
                  {['suitTab', 'modules', 'serviceTab'].map(key => (
                    <Tabs.Tab key={key} selected={current === key} onClick={() => setPage(key)}>
                      {labels[key]}
                    </Tabs.Tab>
                  ))}
                </Tabs>
              </Stack.Item>
            )}
            <Stack.Item grow style={{ overflowY: 'auto', minHeight: 0 }}>
              {/* Keep editors mounted so changing tabs preserves drafts and expanded modules. */}
              <div hidden={current !== 'suitTab'}>
                {control && <Hardware data={data} />}
                <Parameters data={data} act={act} />
                {control && !!info && <Section title={labels.info}>{info}</Section>}
              </div>
              {control && (
                <div hidden={current !== 'modules'}>
                  <Section title={labels.modules}>
                    <Box mb={1}>{labels.selected} · {data.selected || labels.none}</Box>
                    {modules.length === 0 && <Box>{labels.noModules}</Box>}
                    {modules.map(module => <Module key={module.id} module={module} data={data} act={act} />)}
                  </Section>
                </div>
              )}
              {current === 'serviceTab' && <Maintenance data={data} act={act} />}
            </Stack.Item>
          </Stack>
        )}
      </Window.Content>
    </Layout>
  );
};
