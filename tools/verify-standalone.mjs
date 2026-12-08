// Verifies the standalone Yuri's Echo client build deployed in the game folder.
// Usage: node tools/verify-standalone.mjs <standalone|stock|log>
// Env:   YURIS_ECHO_GAME_DIR overrides the game folder (default below).
import { readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';

const gameDir = process.env.YURIS_ECHO_GAME_DIR || 'D:\\Games\\Red Alert 2 LuaAPI';
const mode = process.argv[2];

function readUtf16Strings(exePath) {
  const buf = readFileSync(exePath);
  return {
    hasGate: buf.includes(Buffer.from('Update gate', 'utf16le')),
    hasClickCheck: buf.includes(Buffer.from('Click to check for updates', 'utf16le')),
  };
}

function fail(msg) {
  console.error('FAIL: ' + msg);
  process.exit(1);
}

if (mode === 'standalone') {
  const exe = join(gameDir, 'YurisEchoClient', "Yuri's Echo.exe");
  if (!existsSync(exe)) fail('standalone exe missing: ' + exe);
  const s = readUtf16Strings(exe);
  if (!s.hasGate) fail('standalone exe lacks update-disable gate code (stale build?)');
  if (s.hasClickCheck) fail('standalone exe still contains the click-to-check-for-updates label');
  const core = join(gameDir, 'YurisEchoClient', 'ClientCore.dll');
  if (!existsSync(core)) fail('standalone ClientCore.dll missing');
  const coreBuf = readFileSync(core);
  if (!coreBuf.includes(Buffer.from('cncnet.fnt synced from game.fnt', 'utf16le'))) fail('ClientCore lacks cncnet.fnt sync');
  if (!coreBuf.includes(Buffer.from('LuaAPI: waiting for the spawned game process', 'utf16le'))) fail('ClientCore lacks LuaAPI injection');
  console.log('standalone verification passed');
} else if (mode === 'stock') {
  const exe = join(gameDir, 'Resources', 'clientdx.exe');
  if (!existsSync(exe)) fail('stock client exe missing: ' + exe);
  const s = readUtf16Strings(exe);
  if (s.hasGate) fail('stock CnCNet exe contains fork gate code (stock was overwritten)');
  console.log('stock verification passed');
} else if (mode === 'log') {
  const logPath = join(gameDir, 'Client', 'client.log');
  if (!existsSync(logPath)) fail('client.log missing');
  const log = readFileSync(logPath, 'utf8');
  if (!log.includes('Update gate: mirrors=')) fail('no Update gate line from latest launch');
  if (!log.includes('CheckForUpdates=False')) fail('latest launch did not see updates disabled');
  console.log('log verification passed');
} else if (mode === 'theme') {
  const { createHash } = await import('node:crypto');
  const themeDir = join(gameDir, 'Resources', 'Yuris Echo Theme');
  const bg = readFileSync(join(themeDir, 'MainMenu', 'mainmenubg.png'));
  const w = bg.readUInt32BE(16), h = bg.readUInt32BE(20);
  if (w !== 1366 || h !== 768) fail(`mainmenubg is ${w}x${h}, expected 1366x768`);
  const ini = readFileSync(join(themeDir, 'MainMenu.ini'), 'utf8');
  if (!ini.includes('Visible=False')) fail('MainMenu.ini does not hide lblVersionLabel');
  const dta = readFileSync(join(themeDir, 'DTACnCNetClient.ini'), 'utf8');
  if (!dta.includes('UILabelColor=201,204,211')) fail('DTACnCNetClient.ini UI label color is not the WPF TextPrimary grey');
  const hash = (p) => createHash('sha256').update(readFileSync(p)).digest('hex');
  const themed = join(themeDir, 'MainMenu', 'button.png');
  const stock = join(gameDir, 'Resources', 'Yuri Theme', 'MainMenu', 'button.png');
  if (hash(themed) === hash(stock)) fail('theme button.png is identical to stock (not recolored)');
  console.log('theme verification passed');
} else {
  console.error('usage: node tools/verify-standalone.mjs <standalone|stock|log|theme>');
  process.exit(2);
}
