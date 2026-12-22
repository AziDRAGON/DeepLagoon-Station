import { useEffect, useRef, useState } from 'react';
import { useIcon } from '../interfaces/tguiIcons';
import { TintedSprite } from './PlayerTheme';

// A catalogue can have hundreds of tiles. The browser can watch all of
// their clipping ancestors with one observer, including nested scrollers.
const waiting = new WeakMap<Element, () => void>();
let observer: IntersectionObserver | undefined;

/** Decode only icons that enter the viewport, including horizontal hair carousels. */
export const LazySprite = ({ id, color = '#ffffff' }: { id?: string; color?: string }) => {
  const root = useRef<HTMLSpanElement>(null);
  const [visibleId, setVisibleId] = useState<string>();
  useEffect(() => {
    const node = root.current;
    if (!node || !id || visibleId === id) return;
    observer ??= new IntersectionObserver(entries => {
      for (const entry of entries) {
        if (entry.isIntersecting) waiting.get(entry.target)?.();
      }
    });
    waiting.set(node, () => setVisibleId(id));
    observer.observe(node);
    return () => {
      observer?.unobserve(node);
      waiting.delete(node);
    };
  }, [id, visibleId]);
  const layers = useIcon(visibleId === id ? id || '' : '');
  return <span ref={root} style={{ display: 'block', width: '100%', height: '100%' }}>
    {layers.map((layer, index) => <TintedSprite key={index} image={layer.url} color={color} baseColor={layer.color} />)}
  </span>;
};
