const path = require('path');
const { createViteConfig } = require('./vite.base.config.cjs');
module.exports = (env) => {
  const config = createViteConfig({ entry: 'packages/tgui/index.js', bundleName: 'tgui', globalName: 'Tgui' })(env);
  config.build.outDir = path.resolve(__dirname, '../Resources/Web/DeepLagoon');
  // Keep the shared stylesheet and the tablet's static imports in the entry.
  // Only game windows load additional JS, relative to their packaged document.
  const output = config.build.rollupOptions.output;
  output.format = 'es';
  output.inlineDynamicImports = false;
  output.chunkFileNames = 'tgui-[name].bundle.js';
  config.build.modulePreload = false;
  return config;
};
