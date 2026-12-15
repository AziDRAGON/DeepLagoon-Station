import { memo, useEffect, useMemo, useRef, useState } from 'react';
import { ColorSquare } from '../components/PlayerColorPicker';
import { GridEditorSelect } from './GridEditorSelect';
import { buildRoute, deleteRoutePoint, insertRoutePoint, installRouteDevice, moveRoutePoint, pipePorts, readRoute, routeCells, routeProfile, routeProfiles, routePrototypes } from './gridEditorRouting.mjs';

const rotateAngle=rotation=>-rotation*Math.PI/180;
const empty = () => ({nodes:[],edges:[],source:[],active:null});
export function useGridEditorRoutes({token, act, items, area, nextId, commit, fail, locked, toCell, canvas, layers, activate, isPanning, devices = []}) {
  const [graph,setGraph]=useState(empty), [profileId,setProfileId]=useState('hv');
  const [creating, setCreating] = useState(false);
  const [visible,setVisible]=useState(true), [capped,setCapped]=useState(false), [vertical,setVertical]=useState(false);
  const [history,setHistory]=useState([]), [future,setFuture]=useState([]);
  const [networkColor,setNetworkColor]=useState('#ffffff');
  const [selectedDevices, setSelectedDevices] = useState({ gas: 'GasVentPump', disposal: 'DisposalUnit' });
  const drag=useRef(null), serial=useRef(0);
  const profile=routeProfiles.find(p=>p.id===profileId);
  const editing = !!graph.nodes.length || !!graph.source.length;
  const blocked = locked || layers[profile.kind] === false;
  const selectedNode = graph.nodes.find(node => node.id === graph.active);
  const availableDevices = devices.filter(device => device.kind === profile.kind);
  const selectedDevice = availableDevices.find(device => device.id === selectedDevices[profile.kind]) || availableDevices[0];
  useEffect(()=>{reset();},[token]);
  useEffect(()=>{act('routeVisuals',{prototypes:[...routePrototypes(profile), ...(selectedDevice ? [selectedDevice.id] : []), ...(profile.disposal ? ['DisposalTrunk'] : [])]});},[profileId,token,selectedDevice?.id]);
  const save=()=>{setHistory(h=>[...h.slice(-49),graph]);setFuture([]);};
  const reset=()=>{setGraph(empty());setCreating(false);setHistory([]);setFuture([]);drag.current=null;};
  const edit=cell=>{
    if(blocked)return;
    if(!editing && !creating) {
      const existing = readRoute(items, cell, profile);
      if (!existing) return;
      save();setNetworkColor(existing.source[0]?.color?.slice(0,7)||'#ffffff');
      setGraph({...existing,originalCells:routeCells(existing),active:existing.nodes[0]?.id});
      return;
    }
    setCreating(false);
    save();const id=`r${serial.current++}`;
    setGraph(g=>({...g,nodes:[...g.nodes,{...cell,id}],edges:g.active?[...g.edges,{id:`e${serial.current++}`,a:g.active,b:id,vertical}]:g.edges,active:id}));
  };
  const startDrag=(event,point)=>{
    if(blocked||isPanning()||![0,2].includes(event.button))return;
    event.stopPropagation();event.preventDefault();canvas.current.focus();
    const inserted=insertRoutePoint(graph,point,`r${serial.current++}`),id=inserted.id;
    if(event.button===2||event.shiftKey){removePoint(id,inserted.graph);return;}
    save();drag.current={id,before:graph,base:inserted.graph};setGraph({...inserted.graph,active:id});event.currentTarget.setPointerCapture(event.pointerId);
  };
  const moveDrag=event=>{
    if(!drag.current)return;
    event.stopPropagation();const p=toCell(event);
    p.x=Math.max(area.x,Math.min(area.x+area.width-1,p.x));p.y=Math.max(area.y,Math.min(area.y+area.height-1,p.y));
    const active=drag.current;setGraph({...moveRoutePoint(active.base,active.id,p),active:active.id});
  };
  const endDrag=(event,cancel=false)=>{
    if(!drag.current)return;
    event.stopPropagation();if(cancel)setGraph(drag.current.before);drag.current=null;
    if(event.currentTarget.hasPointerCapture(event.pointerId))event.currentTarget.releasePointerCapture(event.pointerId);
  };
  const removePoint=(id=graph.active,base=graph)=>{
    if(!id||locked)return;
    save();setGraph(deleteRoutePoint(base,id));
  };
  const split=(event,edge)=>{
    if(locked||event.button!==0)return;
    event.preventDefault();event.stopPropagation();save();const p=toCell(event),id=`r${serial.current++}`;
    const inserted=insertRoutePoint(graph,p,id);drag.current={id:inserted.id,before:graph,base:inserted.graph};
    setGraph({...inserted.graph,active:inserted.id});
    event.currentTarget.setPointerCapture(event.pointerId);
  };
  const undo=forward=>{const from=forward?future:history;if(!from.length)return;
    const previous=from[from.length-1];if(forward){setFuture(from.slice(0,-1));setHistory(h=>[...h,graph]);}
    else{setHistory(from.slice(0,-1));setFuture(f=>[...f,graph]);}setGraph(previous);
  };
  const finish=()=>{
    if(locked)return;
    try{const result=buildRoute(items,graph,profile,graph.source,nextId,capped);commit(result);reset();}
    catch(error){fail(error.message);}
  };
  const install = () => {
    if (blocked || !selectedNode || !selectedDevice) return;
    try {
      const source = buildRoute(items, graph, profile, graph.source, nextId, capped).items;
      const result = installRouteDevice(source, selectedNode, profile, selectedDevice, nextId);
      commit(result); reset();
    } catch (error) { fail(error.message); }
  };
  const paintNetwork=()=>{
    if(locked||profile.kind!=='gas'||!graph.source.length)return;
    const color=networkColor+'ff';
    const fingerprint=cells=>JSON.stringify(cells.map(({x,y,mask})=>[x,y,mask]).sort((a,b)=>a[0]-b[0]||a[1]-b[1]));
    try {
      const result=fingerprint(routeCells(graph))===fingerprint(graph.originalCells||[])
        ? {items,ids:graph.source.map(item=>item.id)} : buildRoute(items,graph,profile,graph.source,nextId,capped);
      const ids=new Set(result.ids);
      commit({items:result.items.map(item=>ids.has(item.id)?{...item,color}:item)});
      reset();
    } catch(error) { fail(error.message); }
  };
  const cells=useMemo(()=>routeCells(graph),[graph]);
  const controls=<>
    <GridEditorSelect aria-label="Режим трассы" value={profile.kind} disabled={locked||editing}
      options={[{ value: 'wire', label: 'Провода' }, { value: 'gas', label: 'Газовые трубы' }, { value: 'disposal', label: 'Мусоросброс' }]}
      onChange={kind=>{reset();setProfileId(routeProfiles.find(p=>p.kind===kind).id);}} />
    <GridEditorSelect title={profile.name} aria-label="Тип сети" value={profileId} disabled={locked||editing}
      options={routeProfiles.filter(p=>p.kind===profile.kind).map(p=>({ value: p.id, label: p.name }))}
      onChange={id=>{reset();setProfileId(id);}} />
    {!editing && <button disabled={blocked} aria-pressed={creating} onClick={() => { activate(); setCreating(!creating); }}>Новая трасса</button>}
    {creating && <small>Выберите первую клетку трассы.</small>}
    <label><input type="checkbox" checked={vertical} onChange={e=>setVertical(e.target.checked)}/>Новые участки сначала по вертикали</label>
    {profile.kind==='gas'&&<label><input type="checkbox" checked={capped} onChange={e=>setCapped(e.target.checked)}/>Закрытые концы труб</label>}
    {profile.kind !== 'wire' && <>
      <label>Устройство<GridEditorSelect aria-label="Устройство" value={selectedDevice?.id || ''} disabled={locked || !availableDevices.length}
        options={availableDevices.map(device => ({value: device.id, label: device.name}))}
        onChange={id => setSelectedDevices(previous => ({...previous, [profile.kind]: id}))} /></label>
      <button disabled={blocked || !selectedNode || !selectedDevice} onClick={install}>Установить на выбранном узле</button>
    </>}
    {(!!graph.nodes.length||!!graph.source.length)&&<>
      {profile.kind==='gas'&&!!graph.source.length&&<>
        <ColorSquare label="Цвет pipenet" value={networkColor} disabled={locked} onChange={setNetworkColor} />
        <button disabled={locked} onClick={paintNetwork}>Покрасить pipenet в черновике</button>
      </>}
      <span>Точек: {cells.length} · клеток: {cells.length}</span>
      <button disabled={locked} onClick={finish}>Трассу в черновик · Enter</button>
      <button disabled={locked} onClick={()=>removePoint()}>Удалить точку</button>
      <button onClick={reset}>Отменить трассу · Esc</button>
    </>}
  </>;
  return {graph,profile,cells,visible,setVisible,controls,edit,startDrag,moveDrag,endDrag,split,finish,reset,removePoint,undo,
    capped,previewItems:makeId=>buildRoute(items,graph,profile,graph.source,makeId,capped),canUndo:!!history.length,canRedo:!!future.length,editing,dragging:()=>!!drag.current};
}

export const GridEditorNetworks=memo(({items,layers,area,view,cellSize})=>{
  const canvas=useRef(null);
  const networks=useMemo(()=>{
    const entries=items.map(item=>({item,profile:routeProfile(item)})).filter(({profile})=>profile &&
      layers[profile.kind] !== false && (!layers.networkProfile || profile.id === layers.networkProfile));
    const keys=new Set(entries.map(({item,profile})=>`${profile.id}:${Math.floor(item.x)}:${Math.floor(item.y)}`));
    return entries.map(({item,profile})=>{
      let mask=pipePorts(item,profile);
      if(profile.cable) {mask=0;for(const [dx,dy,bit] of [[0,1,1],[0,-1,2],[-1,0,4],[1,0,8]])
        if(keys.has(`${profile.id}:${Math.floor(item.x)+dx}:${Math.floor(item.y)+dy}`))mask|=bit;}
      return {item,profile,mask};
    });
  },[items,layers]);
  useEffect(()=>{
    const ctx=canvas.current.getContext('2d');ctx.clearRect(0,0,view.width,view.height);
    for(const {item,profile,mask} of networks){
      const pipeOffset = (profile.pipeOffset || 0) * cellSize;
      const x=(item.x-area.x)*cellSize-view.left+pipeOffset,y=(area.y+area.height-item.y)*cellSize-view.top-pipeOffset;
      if(x< -cellSize||y< -cellSize||x>view.width+cellSize||y>view.height+cellSize)continue;
      const offset=(profile.id==='mv'?-1:profile.id==='lv'?1:0)*Math.min(4,cellSize/8);
      const color=profile.kind==='gas'&&item.color&&!/^#ffffff(ff)?$/i.test(item.color)?item.color:profile.color;
      ctx.strokeStyle=color;ctx.lineWidth=Math.max(1,Math.min(4,cellSize/7));ctx.beginPath();
      for(const [dx,dy,bit] of [[0,-1,1],[0,1,2],[-1,0,4],[1,0,8]])if(mask&bit){ctx.moveTo(x+offset,y+offset);ctx.lineTo(x+offset+dx*cellSize/2,y+offset+dy*cellSize/2);}
      ctx.stroke();ctx.fillStyle=color;ctx.fillRect(x+offset-2,y+offset-2,4,4);
      if(profile.disposal&&item.prototype.includes('Junction')){
        const direction=rotateAngle(item.rotation||0);ctx.save();ctx.translate(x,y);ctx.rotate(direction);
        ctx.fillStyle='#fff4c6';ctx.beginPath();ctx.moveTo(0,5);ctx.lineTo(-3,-2);ctx.lineTo(3,-2);ctx.closePath();ctx.fill();ctx.restore();
      }
    }
  },[networks,area,view,cellSize]);
  return <canvas ref={canvas} className="GridEditor__scene GridEditor__networks" width={Math.max(1,view.width)} height={Math.max(1,view.height)} style={{left:view.left,top:view.top,width:view.width,height:view.height}} aria-hidden="true"/>;
});

export function GridEditorRouteHandles({route,area,view,cellSize,locked}) {
  const canvas=useRef(null);
  const pipeOffset = (route.profile.pipeOffset || 0) * cellSize;
  const position=p=>({x:(p.x+.5-area.x)*cellSize-view.left+pipeOffset,y:(area.y+area.height-p.y-.5)*cellSize-view.top-pipeOffset});
  const nodes=useMemo(()=>new Map(route.graph.nodes.map(node=>[`${node.x}:${node.y}`,node])),[route.graph.nodes]);
  const cells=useMemo(()=>new Map(route.cells.map(cell=>[`${cell.x}:${cell.y}`,cell])),[route.cells]);
  useEffect(()=>{
    const ctx=canvas.current.getContext('2d');ctx.clearRect(0,0,view.width,view.height);
    ctx.strokeStyle=route.profile.color;ctx.fillStyle=route.profile.color;ctx.lineWidth=Math.max(1,Math.min(5,cellSize/6));
    for(const cell of route.cells){
      const p=position(cell);if(p.x< -cellSize||p.y< -cellSize||p.x>view.width+cellSize||p.y>view.height+cellSize)continue;
      ctx.beginPath();for(const [dx,dy,bit]of [[0,-1,1],[0,1,2],[-1,0,4],[1,0,8]])if(cell.mask&bit){ctx.moveTo(p.x,p.y);ctx.lineTo(p.x+dx*cellSize/2,p.y+dy*cellSize/2);}ctx.stroke();
      ctx.beginPath();ctx.arc(p.x,p.y,Math.max(1,Math.min(4,cellSize/6)),0,Math.PI*2);ctx.fill();
    }
  },[route.cells,route.profile.color,pipeOffset,area,view,cellSize]);
  const hit=event=>{
    const rect=event.currentTarget.getBoundingClientRect();
    const cell={x:Math.floor(area.x+(view.left+event.clientX-rect.left)/cellSize),y:Math.floor(area.y+area.height-(view.top+event.clientY-rect.top)/cellSize)};
    if(cells.has(`${cell.x}:${cell.y}`))route.startDrag(event,cell);
  };
  return <div className="GridEditor__routeHandles" onContextMenu={event=>{event.preventDefault();event.stopPropagation();}} style={{left:view.left,top:view.top,width:view.width,height:view.height}}>
    <canvas ref={canvas} width={view.width} height={view.height} className="GridEditor__routeCanvas" onPointerDown={hit}
      onPointerMove={route.moveDrag} onPointerUp={e=>route.endDrag(e)} onPointerCancel={e=>route.endDrag(e,true)}/>
    {cellSize>=10&&route.cells.map((cell,i)=>{
      const node=nodes.get(`${cell.x}:${cell.y}`)||{...cell,id:`cell:${cell.x}:${cell.y}`},p=position(node);
      if(p.x< -10||p.y< -10||p.x>view.width+10||p.y>view.height+10)return null;
      const size=Math.min(16,cellSize*.6);
      return <button key={node.id} aria-label={`Точка трассы ${i+1}`} disabled={locked} className={route.graph.active===node.id?'active':''}
        style={{left:p.x,top:p.y,width:size,height:size}} onPointerDown={e=>route.startDrag(e,node)}
        onPointerMove={route.moveDrag} onPointerUp={e=>route.endDrag(e)} onPointerCancel={e=>route.endDrag(e,true)} title={`${node.x}, ${node.y}`}/>;
    })}
  </div>;
}
