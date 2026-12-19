import { memo } from 'react';
import { LazySprite } from '../../components/LazySprite';
import { TintedSprite } from '../../components/PlayerTheme';
import './HairThumbnail.scss';

// Each directional PNG is already an isolated RSI frame. Measure its opaque
// pixels once, before applying the tint, and keep all layers in that same frame.
const extents = new Map();
let probe;
const bounds = image => {
  const source = image.currentSrc;
  if (extents.has(source)) return extents.get(source);
  const size = Math.max(image.naturalWidth, image.naturalHeight);
  if (!size) return null;
  if (size > 128 || !source.startsWith('data:image/png')) return [0, 0, 1, 1];
  probe ??= document.createElement('canvas').getContext('2d', { willReadFrequently: true });
  if (probe.canvas.width !== size) probe.canvas.width = probe.canvas.height = size;
  else probe.clearRect(0, 0, size, size);
  probe.drawImage(image, (size - image.naturalWidth) / 2, (size - image.naturalHeight) / 2);
  const rgba = probe.getImageData(0, 0, size, size).data;
  let left = size, top = size, right = 0, bottom = 0;
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      if (!rgba[4 * (y * size + x) + 3]) continue;
      left = Math.min(left, x);
      top = Math.min(top, y);
      right = Math.max(right, x + 1);
      bottom = Math.max(bottom, y + 1);
    }
  }
  const box = right ? [left / size, top / size, right / size, bottom / size] : null;
  if (extents.size >= 512) extents.delete(extents.keys().next().value);
  extents.set(source, box);
  return box;
};

const fit = event => {
  const frame = event.currentTarget;
  let left = 1, top = 1, right = 0, bottom = 0;
  for (const image of frame.querySelectorAll('img')) {
    if (!image.complete) continue;
    const box = bounds(image);
    if (!box) continue;
    left = Math.min(left, box[0]);
    top = Math.min(top, box[1]);
    right = Math.max(right, box[2]);
    bottom = Math.max(bottom, box[3]);
  }
  if (!right) return;
  // Leave a margin for the outermost pixels, including the ends of long beards.
  frame.style.setProperty('--head-size', 92 / Math.max(.4, right - left, bottom - top) + '%');
  frame.style.setProperty('--head-x', -50 * (left + right) + '%');
  frame.style.setProperty('--head-y', -50 * (top + bottom) + '%');
};

export const HairThumbnail = memo(({ face, item, angle = 'front', color }) => {
  const icon = item.iconId && (angle === 'front' ? item.iconId : angle + '/' + item.iconId);
  return <div className="CharacterEditor__sprite HairThumbnail" aria-hidden="true">
    <div className="HairThumbnail__frame" onLoadCapture={fit}>
      {face && <img src={face} alt="" draggable={false} />}
      {icon ? <LazySprite key={icon} id={icon} color={color} />
        : (item[angle] || item.images)?.map((image, i) => <TintedSprite key={i} image={image.url} color={color} />)}
    </div>
  </div>;
});
