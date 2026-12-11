import { execFile, spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const AVALONIA_ROOT = path.resolve(__dirname, '..');
const AVALONIA_EXE = path.join(AVALONIA_ROOT, 'bin', 'OrcaPet.exe');
const WPF_EXE = process.argv[2] || path.resolve(AVALONIA_ROOT, '..', 'orca-pet', 'bin', 'OrcaPet.exe');

function sleep(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

function queryPetProcessInfo(expectedExePath) {
  return new Promise((resolve) => {
    const exeNorm = path.resolve(expectedExePath).replace(/'/g, "''");
    const script = `$target = '${exeNorm}'.ToLowerInvariant(); $w = Get-CimInstance Win32_Process -Filter "Name='OrcaPet.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant() -eq $target } | Select-Object -First 1; if ($w) { $p = Get-Process -Id $w.ProcessId -ErrorAction SilentlyContinue; if ($p) { $ws = [Math]::Round($p.WorkingSet64 / 1MB, 1); Write-Output ($p.Id.ToString() + '|' + $ws.ToString('F1', [System.Globalization.CultureInfo]::InvariantCulture)) } else { Write-Output 'NONE' } } else { Write-Output 'NONE' }`;
    execFile('powershell.exe', ['-NoProfile', '-Command', script], { windowsHide: true, timeout: 5000 }, (err, stdout) => {
      if (err || !stdout) return resolve({ running: false, pid: null, memoryMb: 0 });
      const txt = stdout.trim();
      if (!txt || txt === 'NONE') return resolve({ running: false, pid: null, memoryMb: 0 });
      const [pidStr, memStr] = txt.split('|');
      const pid = Number(pidStr) || null;
      resolve({ running: Boolean(pid), pid, memoryMb: Number(memStr) || 0 });
    });
  });
}

function killPetProcess(targetPid, expectedExePath) {
  return new Promise((resolve) => {
    const safePath = path.resolve(expectedExePath).replace(/'/g, "''");
    const pidNum = Number(targetPid);
    const script = Number.isInteger(pidNum) && pidNum > 0
      ? `$target = '${safePath}'.ToLowerInvariant(); $w = Get-CimInstance Win32_Process -Filter "ProcessId=${pidNum}" -ErrorAction SilentlyContinue | Select-Object -First 1; if ($w -and $w.ExecutablePath -and $w.ExecutablePath.ToLowerInvariant() -eq $target) { Stop-Process -Id ${pidNum} -Force -ErrorAction SilentlyContinue }`
      : `$target = '${safePath}'.ToLowerInvariant(); Get-CimInstance Win32_Process -Filter "Name='OrcaPet.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.ToLowerInvariant() -eq $target } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }`;
    execFile('powershell.exe', ['-NoProfile', '-Command', script], { windowsHide: true, timeout: 5000 }, () => resolve());
  });
}

if (!fs.existsSync(AVALONIA_EXE)) throw new Error(`Missing Avalonia exe: ${AVALONIA_EXE}`);
if (!fs.existsSync(WPF_EXE)) throw new Error(`Missing WPF exe: ${WPF_EXE}`);

let wpfInfo = await queryPetProcessInfo(WPF_EXE);
if (!wpfInfo.running) {
  throw new Error('Expected WPF OrcaPet.exe to be running before coexistence test.');
}

// Launch Avalonia pet alongside WPF pet
let avChild = null;
let avInfo = await queryPetProcessInfo(AVALONIA_EXE);
if (!avInfo.running) {
  avChild = spawn(AVALONIA_EXE, [], { cwd: path.dirname(AVALONIA_EXE), detached: false, stdio: 'ignore' });
  await sleep(3000);
  avInfo = await queryPetProcessInfo(AVALONIA_EXE);
}

console.log(JSON.stringify({ step: 'both_running', wpfInfo, avInfo }));
if (!wpfInfo.running || !avInfo.running || wpfInfo.pid === avInfo.pid) {
  throw new Error('Failed to isolate WPF and Avalonia PIDs!');
}

// 1. Deliberately pass WPF PID with Avalonia expectedExePath -> MUST NOT kill WPF!
await killPetProcess(wpfInfo.pid, AVALONIA_EXE);
await sleep(500);
const wpfAfterWrongKill = await queryPetProcessInfo(WPF_EXE);
console.log(JSON.stringify({ step: 'after_wrong_path_kill', wpfAfterWrongKill }));
if (!wpfAfterWrongKill.running || wpfAfterWrongKill.pid !== wpfInfo.pid) {
  throw new Error('WPF process was wrongly killed by mismatched ExecutablePath!');
}

// 2. Kill Avalonia PID with Avalonia expectedExePath -> MUST stop Avalonia and keep WPF alive!
await killPetProcess(avInfo.pid, AVALONIA_EXE);
await sleep(800);
const avAfterRightKill = await queryPetProcessInfo(AVALONIA_EXE);
const wpfAfterRightKill = await queryPetProcessInfo(WPF_EXE);
console.log(JSON.stringify({ step: 'after_right_path_kill', avAfterRightKill, wpfAfterRightKill }));
if (avAfterRightKill.running || !wpfAfterRightKill.running || wpfAfterRightKill.pid !== wpfInfo.pid) {
  throw new Error('Avalonia kill did not cleanly isolate WPF!');
}

console.log('DUAL_COEXISTENCE_PASS');
