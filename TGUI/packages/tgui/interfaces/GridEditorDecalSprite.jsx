import { useEffect, useRef } from 'react';
import { tintSprite } from './gridEditorTint.mjs';

export const GridEditorDecalSprite = ({ image, color, cellSize, native }) => {
  const canvas = useRef(null);
  const plain = /^#ffffff(ff)?$/i.test(color);
  useEffect(() => {
    const target = canvas.current;
    if (plain || !target || !image.url) return;
    const source = new Image();
    source.onload = () => {
      // Virtualized catalog rows can unmount before React runs passive cleanup.
      if (canvas.current !== target) return;
      const context = target.getContext('2d');
      if (!context) return;
      target.width = source.width; target.height = source.height;
      context.drawImage(tintSprite(source, color), 0, 0);
    };
    source.src = image.url;
    return () => { source.onload = null; };
  }, [image.url, color, plain]);
  const width=(image.width||32)*cellSize/32,height=(image.height||32)*cellSize/32;
  const style = native ? { position:'absolute',left:'50%',top:'50%',width,height,maxWidth:'none',maxHeight:'none',transform:'translate(-50%,-50%)' } : {position:'absolute',left:0,top:0,width:'100%',height:'100%',objectFit:'contain',imageRendering:'pixelated'};
  return plain ? <img src={image.url || undefined} alt="" draggable={false} aria-hidden="true" style={style} />
    : <canvas ref={canvas} aria-hidden="true" style={style} />;
};
