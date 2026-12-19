/**
 * @file
 * @copyright 2020 Aleksej Komarov
 * @license MIT
 */

import { selectBackend } from './backend';
import { Icon, Stack } from './components';
import { KitchenSink } from './debug';
import { selectDebug } from './debug/selectors';
import { IS_DEVELOPMENT } from './env';
import { Window } from './layouts/Window';
import { ArtStudio } from './interfaces/ArtStudio';
import { ArtTablet } from './interfaces/ArtTablet';

const interfaceModules = import.meta.glob(
  [
    './interfaces/**/*.{js,jsx,tsx}',
    // Tablet and its editor must work on the standalone single-script HTTP route.
    '!./interfaces/ArtTablet.jsx',
    '!./interfaces/ArtStudio.jsx',
    '!./interfaces/ArtStudioColorPalette.jsx',
    '!./interfaces/useArtDraft.js',
    // These are parts of a single vending window, not independently routed interfaces.
    '!./interfaces/VendingMachine/{BrandDisplay,CabinetWear,ProductShelves}.tsx',
    // Jest test files must never be bundled: a top-level describe() would
    // crash the whole bundle at boot.
    '!./interfaces/**/*.{test,spec}.{js,jsx,tsx}',
    '!./interfaces/**/__tests__/**',
  ],
);
// A stable component identity keeps local form state and focus across updates.
const routes = new Map([['ArtStudio', ArtStudio], ['ArtTablet', ArtTablet]]);

const routingError = (type, name) => () => {
  return (
    <Window>
      <Window.Content scrollable>
        {type === 'notFound' && (
          <div>Interface <b>{name}</b> was not found.</div>
        )}
        {type === 'missingExport' && (
          <div>Interface <b>{name}</b> is missing an export.</div>
        )}
      </Window.Content>
    </Window>
  );
};

const SuspendedWindow = () => {
  return (
    <Window>
      <Window.Content scrollable />
    </Window>
  );
};

const RefreshingWindow = () => {
  return (
    <Window height={130} title="Loading" width={150}>
      <Window.Content>
        <Stack align="center" fill justify="center" vertical>
          <Stack.Item>
            <Icon color="blue" name="toolbox" spin size={4} />
          </Stack.Item>
          <Stack.Item>
            Please wait...
          </Stack.Item>
        </Stack>
      </Window.Content>
    </Window>
  );
};

const resolveInterfaceComponent = (esModule, name) => {
  if (!esModule) {
    return null;
  }
  if (typeof esModule === 'function') {
    return esModule;
  }
  if (esModule[name]) {
    return esModule[name];
  }
  const defaultExport = esModule.default;
  if (defaultExport?.[name]) {
    return defaultExport[name];
  }
  if (typeof defaultExport === 'function') {
    return defaultExport;
  }
  return null;
};

export const getRoutedComponent = (store, onLoaded) => {
  const state = store.getState();
  const { suspended, config } = selectBackend(state);
  if (suspended) {
    return SuspendedWindow;
  }
  if (config.refreshing) {
    return RefreshingWindow;
  }
  if (IS_DEVELOPMENT) {
    const debug = selectDebug(state);
    // Show a kitchen sink
    if (debug.kitchenSink) {
      return KitchenSink;
    }
  }
  const name = config?.interface;
  if (routes.has(name)) return routes.get(name);
  const interfacePathCandidates = [
    `./interfaces/${name}.tsx`,
    `./interfaces/${name}.js`,
    `./interfaces/${name}.jsx`,
    `./interfaces/${name}/index.tsx`,
    `./interfaces/${name}/index.js`,
    `./interfaces/${name}/index.jsx`,
  ];
  const load = interfacePathCandidates
    .map(path => interfaceModules[path])
    .find(Boolean);
  if (!load) return routingError('notFound', name);
  // Don't commit a Suspense fallback. It can delay the first paint by 300ms.
  // Redux continues accepting updates while this route is loading.
  routes.set(name, null);
  load().then(esModule => {
    const Component = resolveInterfaceComponent(esModule, name);
    if (!Component && IS_DEVELOPMENT) {
      console.error(`Interface ${name} is missing an export.`, { exports: Object.keys(esModule) });
    }
    routes.set(name, Component || routingError('missingExport', name));
  }, error => {
    // Surface the failure in the usual error boundary, including its reload button.
    routes.set(name, () => { throw error; });
  }).then(() => {
    const latest = selectBackend(store.getState());
    if (!latest.suspended && latest.config?.interface === name) onLoaded();
  });
  return null;
};
