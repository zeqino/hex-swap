// Optional HTTPS transport test. Isolated from all game processes and user settings.
const {execFileSync,spawn} = require('node:child_process')
const fs = require('node:fs')
const https = require('node:https')
const assert = require('node:assert/strict')
const path = require('node:path')
const openssl = process.argv.slice(2).find(arg=>arg!=='--reject-early') ?? 'openssl'
const folder = fs.mkdtempSync(path.join(require('node:os').tmpdir(),'HexSwap-'))
const certFile = path.join(folder,'cert.pem')
const keyFile = path.join(folder,'key.pem')
const args = ['req','-x509','-newkey','rsa:2048','-nodes','-keyout',keyFile,
  '-out',certFile,'-days','1','-subj','/CN=localhost']
execFileSync(openssl,args,{stdio:'ignore',windowsHide:true})
const server = https.createServer({cert:fs.readFileSync(certFile),key:fs.readFileSync(keyFile)})
fs.unlinkSync(keyFile)
fs.unlinkSync(certFile)
fs.rmdirSync(folder)
let created = false
let lobbyShown = false
let accepted = false
let current = 103
let returned = false
let rejectEarly = process.argv.includes('--reject-early')
server.on('tlsClientError',e => console.error(e.message))
const requests = []
server.on('request',(req,res)=>{
  assert.equal(req.headers.authorization,'Basic ' + Buffer.from('riot:fixture').toString('base64'))
  const route = req.method + ' ' + req.url
  requests.push(route)
  res.setHeader('Content-Type','application/json')
  switch(route) {
    case 'GET /lol-game-data/assets/v1/champion-summary.json':
      return res.end('\uFEFF' + JSON.stringify([{id:103,name:'九尾妖狐',description:'阿狸'}]))
    case 'GET /lol-game-data/assets/v1/champion-icons/103.png':
      res.setHeader('Content-Type','image/png')
      return res.end(fs.readFileSync('ui/icons/103.png'))
    case 'GET /lol-gameflow/v1/session': {
      if (!created) {
        res.writeHead(404)
        return res.end()
      }
      if (!lobbyShown) {
        lobbyShown = true
        return res.end(JSON.stringify({phase:'Lobby',gameData:{queueId:2400}}))
      }
      const postGame = rejectEarly ? 'PreEndOfGame' : 'EndOfGame'
      const phase = returned ? 'Lobby' : current === 81 ? postGame : accepted ? 'ChampSelect' : 'ReadyCheck'
      return res.end(JSON.stringify({phase,gameData:{queue:{id:2400},gameId:5000000000}}))
    }
    case 'GET /lol-gameflow/v1/gameflow-phase':
      return res.end(JSON.stringify(created ? 'Lobby' : 'None'))
    case 'GET /lol-lobby/v2/lobby':
      assert.equal(created,false)
      res.writeHead(404)
      return res.end()
    case 'POST /lol-lobby/v2/lobby': {
      assert.equal(created,false)
      assert.deepEqual(requests.slice(-3),['GET /lol-gameflow/v1/gameflow-phase','GET /lol-lobby/v2/lobby',route])
      assert.match(req.headers['content-type'],/^application\/json\b/)
      let body = ''
      req.on('data',chunk=>{ body += chunk })
      return req.on('end',()=>{
        assert.deepEqual(JSON.parse(body),{queueId:2400})
        created = true
        res.writeHead(204)
        res.end()
      })
    }
    case 'POST /lol-lobby/v2/play-again':
      assert.equal(current,81)
      assert.equal(returned,false)
      if (rejectEarly) {
        rejectEarly=false
        res.writeHead(409)
        return res.end()
      }
      returned=true
      break
    case 'GET /lol-matchmaking/v1/ready-check':
      return res.end(JSON.stringify({state:'InProgress',playerResponse:'None'}))
    case 'POST /lol-matchmaking/v1/ready-check/accept':
      assert.equal(accepted,false)
      accepted=true
      break
    case 'GET /lol-champ-select/v1/session':
      return res.end(JSON.stringify({benchEnabled:true,localPlayerCellId:3,
        timer:{phase:'FINALIZATION'},
        myTeam:[99,22,157,current,45].map((championId,cellId)=>({cellId,championId})),
        actions:[[{actorCellId:3,type:'pick',completed:true,isAllyAction:true}]],
        benchChampions:[{championId:current===103?81:103}]}))
    case 'POST /lol-champ-select/v1/session/bench/swap/81':
      assert.equal(current,103)
      current=81
      break
    default: throw Error('Unexpected endpoint')
  }
  res.writeHead(204)
  res.end()
})
server.listen(0,'127.0.0.1',()=>{
  const child = spawn('output/Tests.exe',['--fixture',String(server.address().port)],
    {stdio:'inherit',windowsHide:true})
  child.on('exit',code=>{
    server.close()
    console.log(requests)
    assert.equal(code,0)
    assert.equal(created,true)
    assert.equal(current,81)
    assert.equal(accepted,true)
    assert.equal(returned,true)
    assert.equal(requests.filter(route=>route==='POST /lol-lobby/v2/play-again').length,
      process.argv.includes('--reject-early') ? 2 : 1)
  })
})
