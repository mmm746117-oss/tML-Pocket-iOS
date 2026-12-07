import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import { rmSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
import type { Plugin } from 'vite';

// The iOS candidate uses launcher-owned art. A user's game supplies its own textures.
function iosLauncherArt(): Plugin {
  const omit = ['terraria.png', 'tmodloader.png', 'tml-official-large.png', 'edition-icons/terraria-mobile-store.jpg',
    'forest.webp', 'controls-world-preview.png', 'launch-campfire.png', 'preview.html'];
  return {
    name: 'ios-launcher-art',
    enforce: 'pre',
    transform(code, id) {
      if (!id.includes('/src/') || !/\.(tsx?|css)$/.test(id)) return;
      if (id.endsWith('.css')) {
        return code.replace(/url\(['"]?\/(?:forest\.webp|controls-world-preview\.png|launch-campfire\.png)['"]?\)/g,
          'linear-gradient(135deg, #294555, #192936)');
      }
      return code.replaceAll('/terraria.png', '/edition-icons/folder.svg')
        .replaceAll('/tmodloader.png', '/pocket-launcher.png')
        .replaceAll('/tml-official-large.png', '/pocket-launcher.png')
        .replaceAll('/edition-icons/terraria-mobile-store.jpg', '/edition-icons/android-primary.svg');
    },
    writeBundle(options) {
      if (!options.dir) throw new Error('Missing iOS launcher output directory');
      for (const file of omit) rmSync(resolve(options.dir, file), { force: true });
      writeFileSync(resolve(options.dir, 'ios-ui.txt'), 'iOS launcher assets\n');
    },
  };
}

export default defineConfig(({ mode }) => ({
  plugins: mode === 'ios' ? [iosLauncherArt(), react()] : [react()],
  build: {
    // Android WebView 83 already supports the launcher's origin-scoped message bridge.
    target: 'chrome83',
    sourcemap: true,
    rollupOptions: {
      input: ['index.html', 'game.html'],
      output: {
        manualChunks(id) {
          if (/\/node_modules\/(react|react-dom|scheduler)\//.test(id)) return 'react-vendor';
          if (id.includes('/node_modules/')) return 'vendor';
        },
      },
    },
  },
}));
