// Optional refresh of the offline Data Dragon catalog. Run with node scripts/assets.js 16.24.1
const { promisify } = require('node:util')
const execFile = promisify(require('node:child_process').execFile)
const fs = require('node:fs/promises')
const path = require('node:path')
const version = process.argv[2]
if (!/^\d+\.\d+\.\d+$/.test(version)) throw Error('Expected a Data Dragon patch number')
const repoRoot = path.resolve(__dirname, '..')
const iconsDir = path.join(repoRoot, 'ui', 'icons')
const catalogFile = path.join(repoRoot, 'champions.json')
async function download(assetPath) {
  const {stdout} = await execFile('curl.exe', ['-fsSL','--max-time','20','--retry','2',
    'https://ddragon.leagueoflegends.com/cdn/' + version + '/' + assetPath], {encoding:'buffer', windowsHide:true})
  return stdout
}
async function main() {
  const champions = Object.values(JSON.parse(await download('data/zh_CN/champion.json')).data)
  await fs.mkdir(iconsDir, {recursive:true})
  const names = {}
  const expectedIcons = new Set()
  for (const {key,name,title} of champions) {
    if (!/^\d+$/.test(key)) throw Error('Invalid champion')
    names[key] = {name:title, title:name}
    expectedIcons.add(key + '.png')
  }
  const pending = [...champions]
  await Promise.all(Array.from({length:6}, async () => {
    while (pending.length) {
      const {id,key} = pending.pop()
      if (!/^\w+$/.test(id) || !/^\d+$/.test(key)) throw Error('Invalid champion')
      const icon = await download('img/champion/' + id + '.png')
      if (icon.length < 4 || icon.readUInt32BE(0) !== 0x89504e47) throw Error('Invalid icon')
      await fs.writeFile(path.join(iconsDir, key + '.png'), icon)
    }
  }))
  const existing = await fs.readdir(iconsDir)
  for (const file of existing) {
    if (file.endsWith('.png') && !expectedIcons.has(file))
      await fs.unlink(path.join(iconsDir, file))
  }
  await fs.writeFile(catalogFile, JSON.stringify({version,names}, null, 2) + '\n')
  console.log(champions.length, 'champions')
}
main().catch(e => { console.error(e.message); process.exitCode=1 })
