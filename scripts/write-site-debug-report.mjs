import fs from 'node:fs';
import path from 'node:path';

// Reports contain station identities and bounded error metadata, never media URLs,
// cookies, request bodies or arbitrary exception messages from remote adapters.
const [sweepRoot, decodeRoot, confirmedRoot, outputRoot = 'docs/项目经验/复验'] = process.argv.slice(2);
if (!sweepRoot || !decodeRoot || !confirmedRoot) throw new Error('Usage: node scripts/write-site-debug-report.mjs <sweep> <decode> <confirmed> [output]');
const repositories = ['feimao', 'moyu', 'xiaosa', 'xiaohuban', 'fantaitang', 'aowu', 'wangerxiao'];
function read(file) {
  return fs.existsSync(file) ? fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '').trim().split(/\r?\n/).filter(Boolean).map(JSON.parse) : [];
}
function walk(value) {
  if (!value || typeof value !== 'object') return [];
  return [value, ...Object.values(value).flatMap(walk)];
}
const causes = {
  'android-native-library': '依赖 Android/JNI 原生组件，当前 Windows/JVM 运行时无法加载；需要桌面接口或经过验证的移植。',
  'native-crypto-unverified': '调用尚未移植或验证的原生解密函数；当前库指纹与已验证实现不匹配，不能安全套用旧算法。',
  'external-code-disabled': '外部适配器未启用；这是配置限制，可在确认来源可信后由用户启用。',
  'runtime-missing': '缺少 Java 17 或更高版本运行时；修复运行环境后应重新检查。',
  'desktop-adapter-unavailable': '当前仓库与适配包无可用桌面规则，通用适配无法处理；需要补充该站规则。'
};
function explanation(evidence) {
  const parts = [];
  for (const item of walk(evidence)) {
    if (!['BLOCKED', 'UNSUPPORTED', 'INCOMPLETE'].includes(item.Status)) continue;
    const data = item.Data ?? {};
    if (data.UnavailableReason) parts.push(causes[data.UnavailableReason] ?? '当前运行时尚无对应桌面实现。');
    else if (/超时/.test(item.Summary)) parts.push('请求在本轮预算内超时，不能据此判为不支持。');
    else if (/验证码|Verification|验证/.test(item.Summary)) parts.push('站点要求浏览器验证或验证码，需用户完成验证后重试。');
    else if (/登录|网盘会话/.test(item.Summary)) parts.push('需要有效的账号或网盘会话，本轮未代替用户登录。');
    else if (/HTTP [45]\d\d|上游状态 [45]\d\d/.test(item.Summary)) parts.push(item.Summary.match(/(?:HTTP|上游状态) [45]\d\d/)[0] + '，上游请求失败，需要检查接口、访问条件或资源有效性。');
    else if (data.AdapterErrorType) parts.push('Java 适配器失败（' + data.AdapterErrorType + '）' + (data.AdapterErrorType === 'ExceptionInInitializerError' ? '：Android 初始化未完成，仍需桌面兼容处理。' : '；尚未确认为不可适配。'));
    else if (/InvalidDataException|JsonException|JSONException/.test(item.Summary)) parts.push('返回数据为空、格式或播放字段不符合规则，需要继续检查响应与站点规则。');
    else if (/JavaScriptException/.test(item.Summary)) parts.push('JS 规则执行失败，需要检查规则与当前站点页面。');
    else if (/ArgumentException/.test(item.Summary)) parts.push('规则参数或 URL 格式未被接受，需要修正规则输入。');
    else parts.push('本阶段未通过：' + String(item.Summary).slice(0, 180));
    for (const diagnostic of walk(data)) {
      if (diagnostic.HlsSegmentStatus >= 400) parts.push('媒体清单存在，但抽样分片返回 HTTP ' + diagnostic.HlsSegmentStatus + '，没有可解码的媒体分片。');
      else if (diagnostic.HttpStatus >= 400) parts.push('播放请求返回 HTTP ' + diagnostic.HttpStatus + '，无有效解码数据。');
    }
  }
  const distinct = [...new Set(parts)].map(part => part.replace(/[。；]+$/, ''));
  return distinct.length ? distinct.join('；') + '。' : '';
}
const confirmed = new Map(read(path.join(confirmedRoot, 'probe.jsonl')).map(r => [r.RepositoryId + ':' + r.Key, r]));
const notesFile = path.join(decodeRoot, 'audit-notes.json');
const notes = fs.existsSync(notesFile) ? JSON.parse(fs.readFileSync(notesFile, 'utf8').replace(/^\uFEFF/, '')) : {};
const all = [];
const summaries = [];
for (const repository of repositories) {
  const sweep = read(path.join(sweepRoot, repository, 'probe.jsonl'));
  if (sweep.length === 0) throw new Error('Missing repository: ' + repository);
  const decoded = new Map(['probe.jsonl', 'probe-extra.jsonl'].flatMap(file =>
    read(path.join(decodeRoot, repository, file)).map(r => [r.Key, { ...r, auditPath: 'seven-decode/' + repository + '/' + file }])));
  if (new Set(sweep.map(r => r.Key)).size !== sweep.length) throw new Error('Duplicate station key: ' + repository);
  const records = sweep.map(original => {
    const r = confirmed.get(repository + ':' + original.Key) ?? original;
    const actual = decoded.get(r.Key);
    const metrics = walk(actual?.Play).filter(v => v.Decoder && v.DecodedVideo > 0 && v.FrameSpanMs >= 1000);
    const unsupported = r.Home?.Status === 'UNSUPPORTED';
    const failures = [r.Home, r.Category, r.Search, r.Detail, r.Play,
      actual?.Home, actual?.Category, actual?.Search, actual?.Detail, actual?.Play].filter(Boolean);
    let reason = explanation(failures);
    if (notes[repository + ':' + r.Key]) reason += (reason ? ' ' : '') + notes[repository + ':' + r.Key];
    if (metrics.length && !reason) reason = '抽样线路已连续解码；其他片目、线路和长时间播放尚未逐一验证。';
    if (!reason) reason = r.Play?.Status === 'RESOLVED' ? '已取得播放地址，本条未进行解码验证。' : '本轮未获得完整播放样本；空结果或未抽样不能判定为不可适配。';
    const result = unsupported ? '当前不可适配' : metrics.length ? '短时解码通过' : actual ? '实播抽样受阻' : r.Play?.Status === 'RESOLVED' ? '地址已解析，待实播' : '未完成播放验证';
    return {
      '仓库': r.Repository, '仓库ID': repository, '站点键': r.Key, '名称': r.Name,
      '实现': r.Implementation, '首页': r.Home?.Status ?? '', '分类': r.Category?.Status ?? '',
      '搜索': r.Search?.Status ?? '', '详情': r.Detail?.Status ?? '', '播放解析': r.Play?.Status ?? '',
      '实播': actual?.Play?.Status ?? '未抽样', '结论': result, '原因与限制': reason,
      '视频帧': metrics.reduce((n, m) => n + m.DecodedVideo, 0),
      '证据': actual ? actual.auditPath : confirmed.has(repository + ':' + r.Key) ? 'confirmed-unavailable/probe.jsonl' : 'seven-final/' + repository + '/probe.jsonl'
    };
  });
  all.push(...records);
  summaries.push({ repository, name: sweep[0].Repository, rows: sweep.length, home: sweep.filter(r => r.Home?.Status === 'SAMPLE').length,
    resolved: sweep.filter(r => r.Play?.Status === 'RESOLVED').length,
    unsupported: records.filter(r => r['结论'] === '当前不可适配').length,
    decoded: records.filter(r => r['结论'] === '短时解码通过').length, attempted: decoded.size });
}
const headings = Object.keys(all[0]);
const clean = v => String(v ?? '').replace(/https?:\/\/[^\s；，]+/gi, '[地址省略]').replace(/[\r\n\x00-\x1f]+/g, ' ');
const csv = v => {
  const value = clean(v);
  return '"' + (/^[=+@-]/.test(value) ? "'" : '') + value.replaceAll('"', '""') + '"';
};
fs.mkdirSync(outputRoot, { recursive: true });
fs.writeFileSync(path.join(outputRoot, 'site-debug-2026-12-11.csv'), '\uFEFF' + [headings, ...all.map(r => headings.map(k => r[k]))].map(r => r.map(csv).join(',')).join('\r\n') + '\r\n');
fs.writeFileSync(path.join(outputRoot, 'site-debug-2026-12-11.json'), JSON.stringify({ date: '2026-12-11', total: all.length, summaries }, null, 2) + '\n');
console.log(JSON.stringify({ total: all.length, summaries, unsupported: all.filter(r => r['结论'] === '当前不可适配').map(r => ({ repository: r['仓库'], key: r['站点键'], name: r['名称'], reason: r['原因与限制'] })) }, null, 2));
