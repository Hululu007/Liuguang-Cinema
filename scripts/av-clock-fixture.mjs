// Run only with locally generated test tracks. Single range, loopback, no arbitrary paths.
import { createServer } from 'node:http'
import { join } from 'node:path'
import { openSync, closeSync, readSync, statSync, createReadStream } from 'node:fs'
import { setTimeout as delay } from 'node:timers/promises'

const root = process.argv[2]
const port = 41793
const files = ['video.mp4','a192.m4a','a128.m4a','a64.m4a']
const ranges = files.map((name,i)=>{
    const fd=openSync(join(root,name),'r')
    const head=Buffer.alloc(65536)
    const got=readSync(fd,head)
    closeSync(fd)
    // The generated empty_moov tracks have no declared duration. Supply exactly the
    // 128 s known from the synthetic generator so mp4 demux can expose seek controls.
    for (const type of ['mvhd','mdhd','tkhd']) {
        const p=head.indexOf(type)+4
        if (p<4 || head[p]!==0) throw Error('unexpected clock fixture header')
        if (type==='tkhd') head.writeUInt32BE(128000,p+20)
        else head.writeUInt32BE(128*head.readUInt32BE(p+12),p+16)
    }
    let start=0
    while(start+8<got) {
        const span=head.readUInt32BE(start)
        if(span<8) break
        if(head.toString('ascii',start+4,start+8)==='sidx') return {name,start,end:start+span-1,head:head.subarray(0,start)}
        start+=span
    }
    throw Error('missing sidx in '+name)
})
const sessions=new Map()
function description(code) {
    const adaptations = ranges.map(({name,start,end},i)=>{
        const bits=i===0?26000000:parseInt(name.substring(1))*1000
        const kind=i?'audio':'video'
        const meta=i?'audioSamplingRate="48000"':'width="2560" height="1440" frameRate="60"'
        return '<AdaptationSet id="'+(i+1)+'" mimeType="'+kind+'/mp4" contentType="'+kind+'" segmentAlignment="true"><Representation id="'+i+'" codecs="'+(i?'mp4a.40.2':'avc1.640032')+'" '+meta+' bandwidth="'+bits+'"><BaseURL>http://127.0.0.1:'+port+'/'+code+'/'+name+'</BaseURL><SegmentBase indexRange="'+start+'-'+end+'"><Initialization range="0-'+(start-1)+'"/></SegmentBase></Representation></AdaptationSet>'
    })
    return '<?xml version="1.0" encoding="UTF-8"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" profiles="urn:mpeg:dash:profile:isoff-on-demand:2011" mediaPresentationDuration="PT128S" minBufferTime="PT4S"><Period start="PT0S" duration="PT128S">'+adaptations.join('')+'</Period></MPD>'
}

async function serve(req,res) {
    const [,code,name] = req.url.split('/')
    if (!/^(steady|short|long|audio|early|jitter|outage)-[0-9a-f]{12}$/.test(code)) return res.writeHead(404).end()
    if (name==='main.mpd') {
        const meta=Buffer.from(description(code))
        return res.writeHead(200,{'Content-Length':meta.length,'Content-Type':'application/dash+xml'}).end(meta)
    }
    if (name==='index.json') return res.writeHead(200,{'Content-Type':'application/json'}).end(JSON.stringify(ranges.map(({name,start,end})=>({name,start,end}))))
    if (!files.includes(name)) return res.writeHead(404).end()
    if(!sessions.has(code)) sessions.set(code,{start:performance.now(),mb:0})
    const s=sessions.get(code)
    const file=join(root,name)
    const size=statSync(file).size
    const match=/^bytes=(\d+)-(\d*)$/.exec(req.headers.range||'')
    const start=match ? Number(match[1]):0
    const end=Math.min(size-1,Number(match?.[2]||size-1))
    if (start>end) return res.writeHead(416,{'Content-Range':'bytes */'+size}).end()
    const headers={'Content-Type':name==='video.mp4'?'video/mp4':'audio/mp4','Accept-Ranges':'bytes','Content-Length':end-start+1}
    if (match) headers['Content-Range']='bytes '+start+'-'+end+'/'+size
    res.writeHead(match?206:200,headers)
    if (req.method==='HEAD') return res.end()
    const source=createReadStream(file,{start,end,highWaterMark:65536})
    res.once('close',()=>source.destroy())
    const header = ranges.find(item=>item.name===name).head
    let wait=0,offset=start
    try {
        for await (const chunk of source) {
            if(offset<header.length) header.copy(chunk,0,offset)
            offset+=chunk.length
            const elapsed=performance.now()-s.start
            const v=name==='video.mp4'
            const early=code.startsWith('early')
            const severe=code.startsWith('outage')
            const jitter=code.startsWith('jitter') || severe
            const outages=severe ? [[4200,1600],[14500,12400],[37800,2450]]
                : jitter ? [[5500,1850],[21400,7600],[44700,3650],[61500,1850],[74900,3200]]
                : [[early?4900:12200,code.startsWith('long')||early?7600:code.startsWith('short')?1750:0]]
            const [begin,outage]=outages.find(([time,span])=>elapsed>=time && elapsed<time+span)||[0,0]
            if (v && outage>0) {
                const ms=begin+outage-elapsed
                wait+=ms
                await delay(ms)
            }
            // Delay only the middle of the first audio block. The metadata and tail stay accessible.
            if (!v && code.startsWith('audio') && offset>=196608 && offset<524288 && elapsed<15500) {
                const ms=15500-elapsed
                wait+=ms
                await delay(ms)
            }
            // Request a nominal 14 or 42 Mbps per video connection. The client controls parallelism.
            const perChunk = jitter ? [34,30,48,32,39,27][Math.floor(elapsed/1300)%6] : early?36:12
            await delay(v?perChunk:5)
            if(res.destroyed) break
            if(!res.write(chunk)) await new Promise(resolve=>{
                function resume() { res.off('close',resume); res.off('drain',resume); resolve() }
                res.once('close',resume);res.once('drain',resume)
            })
            s.mb+=chunk.length/1048576
        }
    } catch(err) { if(!res.destroyed) throw err }
    finally {
        if(!res.destroyed) res.end()
        console.log(code,Math.floor(performance.now()-s.start),name,start,end,Math.round(wait),Math.floor(s.mb))
    }
}
createServer((req,res)=>serve(req,res).catch(err=>{console.error(err.message);res.destroy()})).listen(port,'127.0.0.1')
