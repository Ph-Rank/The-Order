// Shared local/native reading layout. Subtrees own horizontal intervals;
// branches widen the drawing instead of routing through unrelated nodes.
(() => {
  'use strict';
  const secondary=n=>n.kind==='collect'||['ending','reference'].includes(n.kind)&&['after','cg','collect'].includes(n.endingType);
  globalThis.guidePrimaryEdges=(nodes,edges)=>{
    const outgoing = new Set(), parents = new Map();
    for (const {from, to} of edges) {
      outgoing.add(from);
      if (!parents.has(to)) parents.set(to, []);
      parents.get(to).push(from);
    }
    const keep = new Set(nodes.filter(n => !secondary(n) && (!outgoing.has(n.id) || n.kind === 'ending')).map(n => n.id));
    // Set iterators visit newly added ancestors. Return the original edge order for both readers.
    for (const id of keep) for (const parent of parents.get(id) || []) keep.add(parent);
    return edges.filter(e=>keep.has(e.to));
  };
  const saveNumber=n=>n.kind==='save'&&/^存档\s*[0-9]{1,4}$/.test(n.label||'')?Number(n.label.match(/[0-9]+/)[0]):Infinity;
  // Contours run from deepest row to root. A straight continuation extends
  // its child's contour in place instead of copying the whole tail per step.
  function placeForest(roots, order) {
    const byId = (a,b) => a.id.localeCompare(b.id,undefined,{numeric:true});
    for (let i=order.length-1;i>=0;i--) {
      const node=order[i];
      const links = node.children;
      links.sort((a,b) => a.to.firstSave-b.to.firstSave || b.to.priority-a.to.priority || byId(a,b));
      const profile = links.length ? links[0].to.profile : [];
      let center = 0;
      if (links.length > 1) {
        for (const edge of links.slice(1)) {
          const branch = edge.to.profile;
          for (let i=1; i<=Math.min(profile.length,branch.length); i++)
            edge.offset = Math.max(edge.offset,profile.at(-i).right-branch.at(-i).left+32);
          const extra = branch.length-profile.length;
          if (extra>0) profile.unshift(...branch.slice(0,extra).map(p=>({left:p.left+edge.offset,right:p.right+edge.offset})));
          for (let i=1; i<=branch.length-Math.max(0,extra); i++) {
            const p=profile.at(-i), q=branch.at(-i);
            p.left=Math.min(p.left,q.left+edge.offset);
            p.right=Math.max(p.right,q.right+edge.offset);
          }
        }
        const mid = Math.floor(links.length/2);
        center = links.length%2 ? links[mid].offset : (links[mid-1].offset+links[mid].offset)/2;
        for (const p of profile) { p.left-=center; p.right-=center; }
        for (const edge of links) edge.offset-=center;
      }
      const own=Math.max(node.width+16,(node.parent?.width||0)+24)/2;
      if (links.length) profile.push({left:Math.min(...links.map(e=>e.offset-e.width/2-12)),right:Math.max(...links.map(e=>e.offset+e.width/2+12))});
      profile.push({left:Math.min(-own,...links.map(e=>e.offset-8)),right:Math.max(own,...links.map(e=>e.offset+8))});
      node.profile=profile;
      node.firstSave=Math.min(saveNumber(node),...links.map(e=>e.to.firstSave));
      node.priority=Math.max(node.weight,...links.map(e=>e.to.priority));
    }
    roots.sort((a,b)=>a.firstSave-b.firstSave||byId(a,b));
    let width=24,height=1;
    const rootY=24+Math.max(0,...roots.map(n=>n.height))/2;
    for (const root of roots) {
      const left=Math.min(...root.profile.map(p=>p.left));
      root.x=width-left; root.y=rootY;
      width+=Math.max(...root.profile.map(p=>p.right))-left+64;
    }
    for (const node of order) {
      if (node.parent) { node.x=node.parent.from.x+node.parent.offset; node.y=node.parent.from.y+112; }
      height=Math.max(height,node.y+node.height/2+24);
    }
    return {width:Math.max(1,width-40),height};
  }
  function exitPorts(nodes) {
    for (const node of nodes) {
      if (node.kind!=='save') continue;
      const list=[...node.children].sort((a,b)=>a.to.x-b.to.x||a.id.localeCompare(b.id,undefined,{numeric:true}));
      const half=Math.floor(list.length/2);
      list.forEach((edge,i)=>edge.side=i<half?-1:list.length%2&&i===half?0:1);
    }
  }
  function route({from,to,side}) {
    const target={x:to.x,y:to.y-to.height/2};
    const start=side?{x:from.x+side*from.width/2,y:from.y}:{x:from.x,y:from.y+from.height/2};
    if(Math.abs(start.x-target.x)<.001)return [start,target];
    if(!side)throw new Error('Vertical continuation lost alignment');
    return [start,{x:target.x,y:start.y},target];
  };
  const curve=points=>{
    const clean=[];for(const p of points)if(!clean.length||Math.hypot(p.x-clean.at(-1).x,p.y-clean.at(-1).y)>.0001)clean.push(p);
    const out=[clean[0]],line=to=>{const a=out.at(-1);if(Math.hypot(to.x-a.x,to.y-a.y)<.0001)return;out.push({x:a.x+(to.x-a.x)/3,y:a.y+(to.y-a.y)/3},{x:a.x+2*(to.x-a.x)/3,y:a.y+2*(to.y-a.y)/3},to);};
    for(let i=1;i+1<clean.length;i++){const a=clean[i-1],b=clean[i],c=clean[i+1],before=Math.hypot(b.x-a.x,b.y-a.y),after=Math.hypot(c.x-b.x,c.y-b.y),r=Math.min(14,before*.45,after*.45),k=.5522847498307936;
      const u={x:(b.x-a.x)/before,y:(b.y-a.y)/before},v={x:(c.x-b.x)/after,y:(c.y-b.y)/after},entry={x:b.x-u.x*r,y:b.y-u.y*r},exit={x:b.x+v.x*r,y:b.y+v.y*r};line(entry);out.push({x:entry.x+u.x*r*k,y:entry.y+u.y*r*k},{x:exit.x-v.x*r*k,y:exit.y-v.y*r*k},exit);}
    line(clean.at(-1));return out;
  };
  function placeCompact(nodes,edges,order) {
    const g = new dagre.graphlib.Graph({multigraph:true}).setGraph({rankdir:'TB',nodesep:28,ranksep:36,edgesep:12,marginx:24,marginy:24});
    for (const n of nodes) g.setNode(n.id,n);
    for (const e of edges) g.setEdge(e.from.id,e.to.id,{width:e.width,height:e.height,labelpos:'c',labeloffset:0},e.id);
    dagre.layout(g);
    const subtree = root => {
      const result=[],todo=[root];
      while(todo.length){const n=todo.pop();result.push(n);for (const e of n.children) todo.push(e.to);}
      return result;
    };
    const shift=(root,dx)=>{for(const n of subtree(root))n.x+=dx;};
    const byX=(a,b)=>a.to.x-b.to.x;
    const saves=links=>links.filter(e=>Number.isFinite(saveNumber(e.to))).sort(byX);
    const reversed=links=>saves(links).some((e,i,a)=>i&&saveNumber(e.to)<saveNumber(a[i-1].to));
    // Keep the compact optimizer's staggered positions. Mirror a branch only
    // when numbered save siblings read backwards; END/collection siblings are
    // free to occupy the useful spaces beside the main continuation.
    for (const node of order) {
      const links=node.children, numbered=saves(links);
      if (numbered.length>1 && saveNumber(numbered[0].to)>saveNumber(numbered.at(-1).to))
        for (const child of subtree(node)) child.x=2*node.x-child.x;
      if (reversed(links)) return null;
      if (links.length%2) {
        const straight=[...links].sort(byX)[Math.floor(links.length/2)].to;
        shift(straight,node.x-straight.x);
      }
    }
    exitPorts(nodes);
    for (const {from,to,side} of edges)
      if (side && side*(to.x-from.x)<=from.width/2+2) shift(to,from.x+side*(from.width/2+16)-to.x);
    // Terminal collections can sit closer when the intervening space is free.
    for (const {from,to,side,width} of edges) {
      if (!side || to.kind!=='collect' || to.children.length) continue;
      const reach=Math.max(from.width/2+16,width/2+28),wanted=from.x+side*reach;
      if (Math.abs(to.x-from.x)>reach+24 && !nodes.some(n=>n!==from&&n!==to&&Math.abs(n.y-to.y)<(n.height+to.height)/2+18&&Math.abs(n.x-wanted)<(n.width+to.width)/2+20)) to.x=wanted;
    }
    const conflicts=()=>{
      const found=[];
      for (const edge of edges) {
        const points=route(edge);
        for (const n of nodes) {
          if (n===edge.from || n===edge.to) continue;
          for (let i=1;i<points.length;i++) {
            const p=points[i-1],q=points[i],left=Math.min(p.x,q.x),right=Math.max(p.x,q.x);
            if (right>n.x-n.width/2-8 && left<n.x+n.width/2+8 && Math.max(p.y,q.y)>n.y-n.height/2-8 && Math.min(p.y,q.y)<n.y+n.height/2+8)
              found.push({edge,n,left,right});
          }
        }
      }
      return found;
    };
    // Keep rank Y coordinates. Resolve a crossing by shifting an independent
    // branch horizontally, preferring a collection-only branch. A continuous
    // chain moves together; moving a terminal off its assigned port is rejected.
    const overlaps=()=>nodes.some((a,i)=>nodes.slice(i+1).some(b=>Math.abs(a.x-b.x)<(a.width+b.width)/2+8&&Math.abs(a.y-b.y)<(a.height+b.height)/2+8));
    // A move that permutes ports must keep the original side clearance.
    for (const e of edges) e.minimum=e.side?1:0;
    function valid() {
      exitPorts(nodes);
      return edges.every(({from,to,side,minimum})=>side ? (to.x-from.x)*side-from.width/2>=minimum-.001 : Math.abs(to.x-from.x)<=.001)
        && !nodes.some(n=>reversed(n.children)) && !overlaps();
    }
    function resolve(found) {
      for (const hit of found) {
        const {edge,n}=hit, left=n.x-n.width/2-8, right=n.x+n.width/2+8, candidates=[];
        function moves(node,blocked,offsets) {
          for (let root=node;root;root=root.parent?.from) {
            const branch=subtree(root);
            if (blocked.some(b=>branch.includes(b))) break;
            const quiet=branch.every(v=>secondary(v)||!['ending','reference'].includes(v.kind)&&v.children.length);
            for (const dx of offsets) candidates.push({branch,dx,quiet});
          }
        }
        moves(edge.to,[n],[left-hit.right-1,right-hit.left+1]);
        moves(n,[edge.from,edge.to],[hit.left-right-1,hit.right-left+1]);
        candidates.sort((a,b)=>Number(b.quiet)-Number(a.quiet)||Math.abs(a.dx)-Math.abs(b.dx)||a.branch.length-b.branch.length);
        for (const {branch,dx} of candidates) {
          for (const v of branch) v.x+=dx;
          if (valid() && conflicts().length<found.length) return true;
          for (const v of branch) v.x-=dx;
        }
      }
      return false;
    }
    exitPorts(nodes);
    // Aligning an odd fan can reorder the middle exit. A vertical span cannot
    // connect its new target. Use the forest before attempting collision checks.
    if (edges.some(e=>!e.side && Math.abs(e.from.x-e.to.x)>=.001)) return null;
    for (let pass=0; ;pass++) {
      const found=conflicts();
      if (!found.length) break;
      if (pass===12 || !resolve(found)) return null;
    }
    if (overlaps()) return null;
    const left=Math.min(...nodes.map(n=>n.x-n.width/2),...edges.map(e=>e.to.x-e.width/2))-24;
    const right=Math.max(...nodes.map(n=>n.x+n.width/2),...edges.map(e=>e.to.x+e.width/2))+24;
    const top=Math.min(...nodes.map(n=>n.y-n.height/2))-24;
    const bottom=Math.max(...nodes.map(n=>n.y+n.height/2))+24;
    for (const n of nodes) { n.x-=left; n.y-=top; }
    return {width:Math.max(1,right-left),height:Math.max(1,bottom-top)};
  }
  // Both renderers pass measured boxes. Keep source order and work on private nodes.
  globalThis.guideLayout=(input,links)=>{
    const nodes=input.map(n=>({...n,children:[]}));
    const index=new Map(nodes.map(n=>[n.id,n]));
    const edges=links.map(e=>{
      const from=index.get(e.from),to=index.get(e.to);
      if (to.parent) throw new Error('Joined route requires a named reference terminal');
      const edge={id:e.id,from,to,width:Math.max(e.choices?90:72,e.width||0),height:e.choices?28:24,side:0,offset:0};
      from.children.push(edge);to.parent=edge;
      if (from.kind!=='save' && from.children.length>1) throw new Error('Non-save continuation requires its own reference root');
      return edge;
    });
    const roots=nodes.filter(n=>!n.parent),order=[],todo=[...roots];
    while(todo.length){const n=todo.pop();order.push(n);for(const e of n.children)todo.push(e.to);}
    if (order.length!==nodes.length) throw new Error('Cyclic reading layout');
    const compact = nodes.length && nodes.length<=128 && edges.length<=192 ? placeCompact(nodes,edges,order) : null;
    const bounds = compact ?? placeForest(roots,order);
    exitPorts(nodes);
    return {...bounds,nodes:nodes.map(({x,y,width,height})=>({x,y,width,height})),
      edges:edges.map(e=>({points:curve(route(e)),label:{x:e.to.x,y:(e.from.y+e.to.y)/2},width:e.width,height:e.height}))};
  };
})();
