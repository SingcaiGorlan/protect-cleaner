//! pcl — ProtectCleaner 核心（Rust，零第三方依赖）
//!  - index：并行遍历建立文件索引（大小/修改时间/类型，跳过符号链接与重解析点），持久化到本地
//!  - query：Everything 风格查询语法，毫秒级检索已建索引
//!  - info ：索引统计
//!
//! 查询语法：
//!   普通词        名称/路径包含（不区分大小写，AND）
//!   !词 或 -词    排除
//!   ext:log;tmp   扩展名（多个用 ; 分隔）
//!   size:>100MB   大小比较（> < = >= <=，支持 B/KB/MB/GB/TB，room 写法 10MB..1GB）
//!   name:foo      仅文件名包含
//!   path:foo      仅路径包含
//!   date:today    今天修改；date:week / date:month / date:>2026-01-01 / date:<2026-01-01
//!   is:file|dir   仅文件 / 仅目录

use std::collections::VecDeque;
use std::env;
use std::fs::{self, File};
use std::io::{BufReader, BufWriter, Read, Write};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Instant, SystemTime, UNIX_EPOCH};

const MAGIC: &[u8; 8] = b"PCLIDX01";

#[derive(Clone)]
struct Entry {
    rel: String,
    size: u64,
    mtime: u64,
    is_dir: bool,
}

struct Index {
    root: String,
    built_at: u64,
    entries: Vec<Entry>,
}

// ------------------------------------------------------------------ index path

fn index_path() -> PathBuf {
    let base = env::var("LOCALAPPDATA")
        .or_else(|_| env::var("HOME"))
        .map(PathBuf::from)
        .unwrap_or_else(|_| PathBuf::from("."));
    base.join("ProtectCleaner").join("index.pcidx")
}

fn unix_now() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0)
}

// ------------------------------------------------------------------ parallel walk

fn should_skip_dir(name: &str, path: &Path) -> bool {
    if name == "System Volume Information" || name == "$Recycle.Bin" || name == "$RECYCLE.BIN" {
        return true;
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if let Ok(md) = fs::symlink_metadata(path) {
            // FILE_ATTRIBUTE_REPARSE_POINT = 0x400
            if md.file_attributes() & 0x400 != 0 {
                return true;
            }
        }
    }
    #[cfg(not(windows))]
    {
        if let Ok(md) = fs::symlink_metadata(path) {
            if md.file_type().is_symlink() {
                return true;
            }
        }
    }
    let _ = name;
    false
}

fn build_index(roots: &[PathBuf], threads: usize) -> Index {
    struct State {
        queue: VecDeque<PathBuf>,
        processing: usize,
        entries: Vec<Entry>,
    }
    let state = Arc::new((
        Mutex::new(State { queue: VecDeque::new(), processing: 0, entries: Vec::new() }),
        Condvar::new(),
    ));
    {
        let mut g = state.0.lock().unwrap();
        for r in roots { g.queue.push_back(r.clone()); }
    }
    let root_str = roots.iter().map(|r| r.to_string_lossy().to_string()).collect::<Vec<_>>().join(";");
    let roots_norm: Vec<PathBuf> = roots.to_vec();
    let threads = threads.max(1).min(16);
    std::thread::scope(|scope| {
        for _ in 0..threads {
            let st = Arc::clone(&state);
            let roots_ref = &roots_norm;
            scope.spawn(move || {
                let (lock, cvar) = &*st;
                let mut local: Vec<Entry> = Vec::new();
                loop {
                    let dir = {
                        let mut g = lock.lock().unwrap();
                        loop {
                            if let Some(d) = g.queue.pop_front() {
                                g.processing += 1;
                                break Some(d);
                            }
                            if g.processing == 0 {
                                break None;
                            }
                            g = cvar.wait(g).unwrap();
                        }
                    };
                    let dir = match dir { Some(d) => d, None => break };
                    let mut subdirs: Vec<PathBuf> = Vec::new();
                    if let Ok(rd) = fs::read_dir(&dir) {
                        for ent in rd.flatten() {
                            let p = ent.path();
                            let name = ent.file_name().to_string_lossy().to_string();
                            let ft = match ent.file_type() { Ok(t) => t, Err(_) => continue };
                            if ft.is_symlink() { continue; }
                            let md = match ent.metadata() { Ok(m) => m, Err(_) => continue };
                            let is_dir = ft.is_dir();
                            if is_dir && should_skip_dir(&name, &p) { continue; }
                            let rel = roots_ref.iter().filter_map(|r| p.strip_prefix(r).ok())
                                .map(|x| x.to_string_lossy().to_string()).next()
                                .unwrap_or_else(|| p.to_string_lossy().to_string());
                            if rel.is_empty() { continue; }
                            let mtime = md.modified().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_secs()).unwrap_or(0);
                            let size = if is_dir { 0 } else { md.len() };
                            local.push(Entry { rel, size, mtime, is_dir });
                            if is_dir { subdirs.push(p); }
                        }
                    }
                    {
                        let mut g = lock.lock().unwrap();
                        g.processing -= 1;
                        g.queue.extend(subdirs);
                        if g.processing == 0 && g.queue.is_empty() {
                            cvar.notify_all();
                        } else {
                            cvar.notify_all();
                        }
                    }
                    if local.len() > 200_000 {
                        let mut g = lock.lock().unwrap();
                        g.entries.extend(local.drain(..));
                    }
                }
                if !local.is_empty() {
                    let mut g = lock.lock().unwrap();
                    g.entries.extend(local);
                }
            });
        }
    });
    let mut st = state.0.lock().unwrap();
    let mut entries = std::mem::take(&mut st.entries);
    drop(st);
    entries.sort_by(|a, b| a.rel.cmp(&b.rel));
    Index { root: root_str, built_at: unix_now(), entries }
}

// ------------------------------------------------------------------ persistence

fn save_index(idx: &Index) -> std::io::Result<()> {
    let p = index_path();
    if let Some(par) = p.parent() { fs::create_dir_all(par)?; }
    let f = File::create(&p)?;
    let mut w = BufWriter::new(f);
    w.write_all(MAGIC)?;
    w.write_all(&idx.built_at.to_le_bytes())?;
    write_str(&mut w, &idx.root)?;
    w.write_all(&(idx.entries.len() as u64).to_le_bytes())?;
    for e in &idx.entries {
        w.write_all(&[if e.is_dir { 1u8 } else { 0u8 }])?;
        w.write_all(&e.size.to_le_bytes())?;
        w.write_all(&e.mtime.to_le_bytes())?;
        write_str(&mut w, &e.rel)?;
    }
    w.flush()?;
    Ok(())
}

fn write_str<W: Write>(w: &mut W, s: &str) -> std::io::Result<()> {
    let b = s.as_bytes();
    w.write_all(&(b.len() as u32).to_le_bytes())?;
    w.write_all(b)
}

fn read_str<R: Read>(r: &mut R) -> std::io::Result<String> {
    let mut lb = [0u8; 4];
    r.read_exact(&mut lb)?;
    let len = u32::from_le_bytes(lb) as usize;
    if len > 64 * 1024 * 1024 { return Err(std::io::Error::new(std::io::ErrorKind::InvalidData, "string too long")); }
    let mut buf = vec![0u8; len];
    r.read_exact(&mut buf)?;
    Ok(String::from_utf8_lossy(&buf).to_string())
}

fn load_index() -> std::io::Result<Index> {
    let p = index_path();
    let f = File::open(&p)?;
    let mut r = BufReader::with_capacity(1 << 20, f);
    let mut magic = [0u8; 8];
    r.read_exact(&mut magic)?;
    if &magic != MAGIC { return Err(std::io::Error::new(std::io::ErrorKind::InvalidData, "bad index magic")); }
    let mut b8 = [0u8; 8];
    r.read_exact(&mut b8)?;
    let built_at = u64::from_le_bytes(b8);
    let root = read_str(&mut r)?;
    r.read_exact(&mut b8)?;
    let count = u64::from_le_bytes(b8) as usize;
    let mut entries = Vec::with_capacity(count.min(5_000_000));
    let mut t = [0u8; 1];
    let mut s8 = [0u8; 8];
    for _ in 0..count {
        r.read_exact(&mut t)?;
        r.read_exact(&mut s8)?;
        let size = u64::from_le_bytes(s8);
        r.read_exact(&mut s8)?;
        let mtime = u64::from_le_bytes(s8);
        let rel = read_str(&mut r)?;
        entries.push(Entry { rel, size, mtime, is_dir: t[0] == 1 });
    }
    Ok(Index { root, built_at, entries })
}

// ------------------------------------------------------------------ query

#[derive(Default, Clone)]
struct Query {
    ands: Vec<String>,
    nots: Vec<String>,
    exts: Vec<String>,
    name_incs: Vec<String>,
    path_incs: Vec<String>,
    min_size: Option<u64>,
    max_size: Option<u64>,
    files_only: bool,
    dirs_only: bool,
    min_mtime: Option<u64>,
    max_mtime: Option<u64>,
}

fn parse_size(s: &str) -> Option<u64> {
    let up = s.trim().to_uppercase();
    if up.is_empty() { return None; }
    let units = [("TB", 1u64 << 40), ("GB", 1u64 << 30), ("MB", 1u64 << 20), ("KB", 1u64 << 10), ("B", 1u64)];
    let mut num: &str = &up;
    let mut mult: u64 = 1;
    for (u, m) in units {
        if up.ends_with(u) {
            num = &up[..up.len() - u.len()];
            mult = m;
            break;
        }
    }
    let v: f64 = num.trim().parse().ok()?;
    if v < 0.0 { return None; }
    Some((v * mult as f64) as u64)
}

fn parse_size_cond(s: &str, q: &mut Query) -> bool {
    let s = s.trim();
    if let Some((a, b)) = s.split_once("..") {
        if let Some(lo) = parse_size(a) { q.min_size = Some(lo); }
        if let Some(hi) = parse_size(b) { q.max_size = Some(hi); }
        return true;
    }
    let (op, rest) = if let Some(r) = s.strip_prefix(">=") { (">=", r) }
        else if let Some(r) = s.strip_prefix("<=") { ("<=", r) }
        else if let Some(r) = s.strip_prefix('>') { (">", r) }
        else if let Some(r) = s.strip_prefix('<') { ("<", r) }
        else if let Some(r) = s.strip_prefix('=') { ("=", r) }
        else { ("=", s) };
    let v = match parse_size(rest) { Some(v) => v, None => return false };
    match op {
        ">" => q.min_size = Some(v.saturating_add(1)),
        ">=" => q.min_size = Some(v),
        "<" => q.max_size = Some(v.saturating_sub(1)),
        "<=" => q.max_size = Some(v),
        "=" => { q.min_size = Some(v); q.max_size = Some(v); }
        _ => {}
    }
    true
}

fn days_from_civil(y: i64, m: u32, d: u32) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let mp = ((m + 9) % 12) as i64;
    let doy = (153 * mp + 2) / 5 + d as i64 - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146097 + doe - 719468
}

fn parse_date(s: &str) -> Option<u64> {
    let now = unix_now();
    match s.to_lowercase().as_str() {
        "today" => {
            let days = (now / 86400) as i64;
            Some((days * 86400) as u64)
        }
        "week" => Some(now.saturating_sub(7 * 86400)),
        "month" => Some(now.saturating_sub(30 * 86400)),
        _ => {
            let parts: Vec<&str> = s.split('-').collect();
            if parts.len() == 3 {
                let y: i64 = parts[0].parse().ok()?;
                let m: u32 = parts[1].parse().ok()?;
                let d: u32 = parts[2].parse().ok()?;
                let days = days_from_civil(y, m, d);
                Some((days * 86400).max(0) as u64)
            } else { None }
        }
    }
}

fn parse_date_cond(s: &str, q: &mut Query) -> bool {
    let s = s.trim();
    let (op, rest) = if let Some(r) = s.strip_prefix(">=") { (">=", r) }
        else if let Some(r) = s.strip_prefix("<=") { ("<=", r) }
        else if let Some(r) = s.strip_prefix('>') { (">", r) }
        else if let Some(r) = s.strip_prefix('<') { ("<", r) }
        else { (">=", s) };
    let v = match parse_date(rest) { Some(v) => v, None => return false };
    match op {
        ">" => q.min_mtime = Some(v + 1),
        ">=" => q.min_mtime = Some(v),
        "<" => q.max_mtime = Some(v.saturating_sub(1)),
        "<=" => q.max_mtime = Some(v),
        _ => {}
    }
    true
}

fn parse_query(text: &str) -> Query {
    let mut q = Query::default();
    for raw in text.split_whitespace() {
        let tok = raw.to_string();
        if let Some(rest) = tok.strip_prefix('!').or_else(|| tok.strip_prefix('-')) {
            if !rest.is_empty() { q.nots.push(rest.to_lowercase()); }
            continue;
        }
        let lower = tok.to_lowercase();
        if let Some(v) = lower.strip_prefix("ext:") {
            for part in v.split(';') {
                let p = part.trim().trim_start_matches('.').to_string();
                if !p.is_empty() { q.exts.push(p); }
            }
        } else if let Some(v) = lower.strip_prefix("size:") {
            if !parse_size_cond(v, &mut q) { q.ands.push(v.to_string()); }
        } else if let Some(v) = lower.strip_prefix("name:") {
            if !v.is_empty() { q.name_incs.push(v.to_string()); }
        } else if let Some(v) = lower.strip_prefix("path:") {
            if !v.is_empty() { q.path_incs.push(v.to_string()); }
        } else if let Some(v) = lower.strip_prefix("date:") {
            if !parse_date_cond(v, &mut q) { q.ands.push(v.to_string()); }
        } else if let Some(v) = lower.strip_prefix("is:") {
            match v {
                "file" => q.files_only = true,
                "dir" | "folder" => q.dirs_only = true,
                _ => q.ands.push(lower.clone()),
            }
        } else {
            q.ands.push(lower);
        }
    }
    q
}

fn wildcard_match(pat: &str, text: &str) -> bool {
    let p: Vec<char> = pat.chars().collect();
    let t: Vec<char> = text.chars().collect();
    let (mut pi, mut ti) = (0usize, 0usize);
    let (mut star, mut match_i) = (usize::MAX, 0usize);
    while ti < t.len() {
        if pi < p.len() && (p[pi] == '?' || p[pi] == t[ti]) {
            pi += 1; ti += 1;
        } else if pi < p.len() && p[pi] == '*' {
            star = pi; match_i = ti; pi += 1;
        } else if star != usize::MAX {
            pi = star + 1; match_i += 1; ti = match_i;
        } else {
            return false;
        }
    }
    while pi < p.len() && p[pi] == '*' { pi += 1; }
    pi == p.len()
}

fn matches_any(pat: &str, name: &str, rel: &str) -> bool {
    if pat.contains('*') || pat.contains('?') {
        wildcard_match(pat, name) || wildcard_match(pat, rel)
    } else {
        name.contains(pat) || rel.contains(pat)
    }
}

fn matches(e: &Entry, q: &Query) -> bool {
    let rel_lower = e.rel.to_lowercase();
    let name = rel_lower.rsplit(['\\', '/']).next().unwrap_or(&rel_lower);
    if q.files_only && e.is_dir { return false; }
    if q.dirs_only && !e.is_dir { return false; }
    if let Some(lo) = q.min_size { if e.size < lo { return false; } }
    if let Some(hi) = q.max_size { if e.size > hi { return false; } }
    if let Some(t) = q.min_mtime { if e.mtime < t { return false; } }
    if let Some(t) = q.max_mtime { if e.mtime > t { return false; } }
    if !q.exts.is_empty() {
        let ext = name.rsplit_once('.').map(|(_, x)| x).unwrap_or("");
        if !q.exts.iter().any(|x| x == ext) { return false; }
    }
    for n in &q.name_incs {
        if (n.contains('*') || n.contains('?')) {
            if !wildcard_match(n, name) { return false; }
        } else if !name.contains(n.as_str()) { return false; }
    }
    for p in &q.path_incs {
        if (p.contains('*') || p.contains('?')) {
            if !wildcard_match(p, &rel_lower) { return false; }
        } else if !rel_lower.contains(p.as_str()) { return false; }
    }
    for a in &q.ands {
        if !matches_any(a, name, &rel_lower) { return false; }
    }
    for n in &q.nots { if rel_lower.contains(n.as_str()) { return false; } }
    true
}

// ------------------------------------------------------------------ time format

#[cfg(windows)]
fn format_local_time(unix: u64) -> String {
    #[repr(C)]
    struct FileTime { low: u32, high: u32 }
    #[repr(C)]
    struct SysTime { year: u16, month: u16, dow: u16, day: u16, hour: u16, minute: u16, second: u16, ms: u16 }
    #[link(name = "kernel32")]
    extern "system" {
        fn FileTimeToLocalFileTime(ft: *const FileTime, out: *mut FileTime) -> i32;
        fn FileTimeToSystemTime(ft: *const FileTime, st: *mut SysTime) -> i32;
    }
    unsafe {
        let ticks = (unix as u64 + 11_644_473_600) * 10_000_000;
        let ft = FileTime { low: ticks as u32, high: (ticks >> 32) as u32 };
        let mut lft = FileTime { low: 0, high: 0 };
        let mut st = SysTime { year: 0, month: 0, dow: 0, day: 0, hour: 0, minute: 0, second: 0, ms: 0 };
        if FileTimeToLocalFileTime(&ft, &mut lft) != 0 && FileTimeToSystemTime(&lft, &mut st) != 0 {
            return format!("{:04}-{:02}-{:02} {:02}:{:02}", st.year, st.month, st.day, st.hour, st.minute);
        }
    }
    format_utc(unix)
}

fn format_utc(unix: u64) -> String {
    let days = (unix / 86400) as i64;
    let rem = unix % 86400;
    // civil_from_days (Howard Hinnant)
    let z = days + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = z - era * 146097;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = if m <= 2 { y + 1 } else { y };
    format!("{:04}-{:02}-{:02} {:02}:{:02}", y, m, d, rem / 3600, (rem % 3600) / 60)
}

#[cfg(not(windows))]
fn format_local_time(unix: u64) -> String { format_utc(unix) }

// ------------------------------------------------------------------ display helpers

fn human_size(n: u64) -> String {
    if n < 1024 { format!("{} B", n) }
    else if n < 1024 * 1024 { format!("{:.1} KB", n as f64 / 1024.0) }
    else if n < 1024 * 1024 * 1024 { format!("{:.1} MB", n as f64 / 1048576.0) }
    else { format!("{:.2} GB", n as f64 / 1073741824.0) }
}

fn json_escape(s: &str) -> String {
    let mut out = String::with_capacity(s.len() + 8);
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => out.push_str(&format!("\\u{:04x}", c as u32)),
            c => out.push(c),
        }
    }
    out
}


// ------------------------------------------------------------------ 刀片：重复文件 / 空间 Top

fn fnv1a64(data: &[u8], mut h: u64) -> u64 {
    for b in data { h ^= *b as u64; h = h.wrapping_mul(0x100000001b3); }
    h
}

fn file_sig(path: &str, size: u64) -> Option<u64> {
    use std::io::{Read, Seek, SeekFrom};
    let mut f = File::open(path).ok()?;
    let mut h: u64 = 0xcbf29ce484222325 ^ size;
    let mut buf = [0u8; 32768];
    let n = f.read(&mut buf).ok()?;
    h = fnv1a64(&buf[..n], h);
    if size > 65536 {
        if f.seek(SeekFrom::Start(size - 32768)).is_ok() {
            if let Ok(n2) = f.read(&mut buf) { h = fnv1a64(&buf[..n2], h); }
        }
    }
    Some(h)
}

fn cmd_dup(args: &[String]) {
    let mut min_size: u64 = 1024 * 1024;
    let mut limit: usize = 30;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--min" if i + 1 < args.len() => { min_size = parse_size(&args[i + 1]).unwrap_or(min_size); i += 2; }
            "--limit" | "-n" if i + 1 < args.len() => { limit = args[i + 1].parse().unwrap_or(limit); i += 2; }
            _ => i += 1,
        }
    }
    let idx = match load_index() { Ok(x) => x, Err(e) => { eprintln!("未找到索引: {}", e); std::process::exit(1); } };
    let t0 = Instant::now();
    let roots: Vec<&str> = idx.root.split(';').collect();
    let full = |rel: &str| -> String {
        if rel.len() > 1 && rel.as_bytes()[1] == b':' { rel.to_string() }
        else { format!("{}{}{}", roots.first().copied().unwrap_or("").trim_end_matches(['\\', '/']), std::path::MAIN_SEPARATOR, rel) }
    };
    // 1) 按大小分组，只有同大小 >=2 的才计算指纹
    let mut by_size: std::collections::HashMap<u64, Vec<&Entry>> = std::collections::HashMap::new();
    for e in idx.entries.iter().filter(|e| !e.is_dir && e.size >= min_size) {
        by_size.entry(e.size).or_default().push(e);
    }
    // 2) 指纹分组
    let mut groups: Vec<(u64, Vec<String>)> = Vec::new();
    for (size, list) in by_size.into_iter().filter(|(_, v)| v.len() >= 2) {
        let mut by_sig: std::collections::HashMap<u64, Vec<String>> = std::collections::HashMap::new();
        for e in &list {
            let p = full(&e.rel);
            if let Some(sig) = file_sig(&p, size) {
                by_sig.entry(sig).or_default().push(p);
            }
        }
        for (_, files) in by_sig.into_iter().filter(|(_, v)| v.len() >= 2) {
            groups.push((size, files));
        }
    }
    groups.sort_by(|a, b| (b.0 * (b.1.len() as u64 - 1)).cmp(&(a.0 * (a.1.len() as u64 - 1))));
    let total_wasted: u64 = groups.iter().map(|(sz, f)| sz * (f.len() as u64 - 1)).sum();
    println!("{:>10}  {:>4}  {:>10}  重复文件组（按可节省空间排序）", "大小", "份数", "可节省");
    println!("{}", "-".repeat(90));
    for (size, files) in groups.iter().take(limit) {
        println!("{:>10}  {:>4}  {:>10}  {}", human_size(*size), files.len(), human_size(size * (files.len() as u64 - 1)), files[0]);
        for f in files.iter().skip(1).take(4) { println!("{:>28}{}", "", f); }
        if files.len() > 5 { println!("{:>28}… 其余 {} 个", "", files.len() - 5); }
    }
    println!("{}", "-".repeat(90));
    println!("共 {} 组重复（≥ {}），可节省 {}，耗时 {:.1} ms", groups.len(), human_size(min_size), human_size(total_wasted), t0.elapsed().as_secs_f64() * 1000.0);
}

fn cmd_space(args: &[String]) {
    let mut limit: usize = 15;
    let mut depth: usize = 2;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--limit" | "-n" if i + 1 < args.len() => { limit = args[i + 1].parse().unwrap_or(limit); i += 2; }
            "--depth" | "-d" if i + 1 < args.len() => { depth = args[i + 1].parse().unwrap_or(depth); i += 2; }
            _ => i += 1,
        }
    }
    let idx = match load_index() { Ok(x) => x, Err(e) => { eprintln!("未找到索引: {}", e); std::process::exit(1); } };
    let t0 = Instant::now();
    let mut agg: std::collections::HashMap<String, (u64, u64)> = std::collections::HashMap::new();
    let mut total: u64 = 0;
    for e in idx.entries.iter().filter(|e| !e.is_dir) {
        total += e.size;
        let parts: Vec<&str> = e.rel.split(['\\', '/']).collect();
        if parts.len() < 2 { continue; }
        let n = depth.min(parts.len() - 1).max(1);
        let key = parts[..n].join("\\");
        let a = agg.entry(key).or_insert((0, 0));
        a.0 += e.size;
        a.1 += 1;
    }
    let mut list: Vec<(String, u64, u64)> = agg.into_iter().map(|(k, (s, c))| (k, s, c)).collect();
    list.sort_by(|a, b| b.1.cmp(&a.1));
    println!("{:>10}  {:>8}  {:>6}  目录（按大小聚合，深度 {}）", "大小", "占比", "文件数", depth);
    println!("{}", "-".repeat(90));
    for (k, s, c) in list.iter().take(limit) {
        let pct = if total > 0 { s * 100 / total } else { 0 };
        println!("{:>10}  {:>7}%  {:>6}  {}", human_size(*s), pct, c, k);
    }
    println!("{}", "-".repeat(90));
    println!("索引文件合计 {}，聚合耗时 {:.1} ms", human_size(total), t0.elapsed().as_secs_f64() * 1000.0);
}


// ------------------------------------------------------------------ 刀片：垃圾清理（基于索引 + 安全规则）

fn junk_group(rel_lower: &str) -> Option<&'static str> {
    let r = rel_lower;
    if r.contains("\\windows\\temp\\") || r.contains("\\appdata\\local\\temp\\") || r.starts_with("temp\\") || r.contains("\\tmp\\") {
        return Some("临时文件 (Temp/TMP)");
    }
    if r.contains("\\google\\chrome\\user data\\") && (r.contains("\\cache\\") || r.contains("\\code cache\\")) {
        return Some("浏览器缓存 (Chrome)");
    }
    if r.contains("\\microsoft\\edge\\user data\\") && (r.contains("\\cache\\") || r.contains("\\code cache\\")) {
        return Some("浏览器缓存 (Edge)");
    }
    if r.contains("\\firefox\\profiles\\") && (r.contains("\\cache2\\") || r.contains("\\startupcache\\")) {
        return Some("浏览器缓存 (Firefox)");
    }
    if r.contains("\\crashdumps\\") { return Some("崩溃转储 (CrashDumps)"); }
    if r.contains("\\inetcache\\") { return Some("IE/系统网页缓存 (INetCache)"); }
    if r.contains("\\npm-cache\\") || r.contains("\\pip\\cache\\") || r.contains("\\nuget\\v3-cache\\")
        || r.contains("\\.cargo\\registry\\cache\\") || r.contains("\\.gradle\\caches\\") || r.contains("\\yarn\\cache\\") {
        return Some("开发工具缓存 (npm/pip/NuGet/cargo/gradle)");
    }
    if r.contains("\\electron\\cache") { return Some("Electron 应用缓存"); }
    if r.contains("\\code\\cache\\") || r.contains("\\code\\cacheddata\\") { return Some("VS Code 缓存"); }
    if r.contains("\\logs\\") && (r.ends_with(".log") || r.contains("\\cbs\\")) { return Some("系统/应用日志"); }
    if r.contains("\\$recycle.bin\\") { return Some("回收站"); }
    None
}

fn cmd_junk(args: &[String]) {
    let mut clean = false;
    let mut min_size: u64 = 0;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--clean" => { clean = true; i += 1; }
            "--min" if i + 1 < args.len() => { min_size = parse_size(&args[i + 1]).unwrap_or(0); i += 2; }
            _ => i += 1,
        }
    }
    let idx = match load_index() { Ok(x) => x, Err(e) => { eprintln!("未找到索引: {}", e); std::process::exit(1); } };
    let t0 = Instant::now();
    let roots: Vec<&str> = idx.root.split(';').collect();
    let full = |rel: &str| -> String {
        if rel.len() > 1 && rel.as_bytes()[1] == b':' { rel.to_string() }
        else { format!("{}{}{}", roots.first().copied().unwrap_or("").trim_end_matches(['\\', '/']), std::path::MAIN_SEPARATOR, rel) }
    };
    let mut groups: std::collections::HashMap<&'static str, (u64, u64, Vec<&Entry>)> = std::collections::HashMap::new();
    for e in idx.entries.iter().filter(|e| !e.is_dir && e.size >= min_size.max(1)) {
        let low = e.rel.to_lowercase();
        if let Some(g) = junk_group(&low) {
            let a = groups.entry(g).or_insert((0, 0, Vec::new()));
            a.0 += e.size;
            a.1 += 1;
            a.2.push(e);
        }
    }
    let mut list: Vec<(&'static str, u64, u64, Vec<&Entry>)> = groups.into_iter().map(|(k, (s, c, v))| (k, s, c, v)).collect();
    list.sort_by(|a, b| b.1.cmp(&a.1));
    let total: u64 = list.iter().map(|x| x.1).sum();
    let total_files: u64 = list.iter().map(|x| x.2).sum();
    println!("{:>10}  {:>8}  {}", "大小", "文件数", "垃圾分组（基于索引匹配安全规则）");
    println!("{}", "-".repeat(80));
    for (name, size, count, _) in &list {
        println!("{:>10}  {:>8}  {}", human_size(*size), count, name);
    }
    println!("{}", "-".repeat(80));
    println!("共 {} 组 / {} 个文件 / {}（匹配耗时 {:.1} ms）", list.len(), total_files, human_size(total), t0.elapsed().as_secs_f64() * 1000.0);
    if clean {
        let mut freed: u64 = 0;
        let mut deleted: u64 = 0;
        let mut errors: u64 = 0;
        for (_, _, _, entries) in &list {
            for e in entries {
                let p = full(&e.rel);
                match fs::remove_file(&p) {
                    Ok(_) => { freed += e.size; deleted += 1; }
                    Err(_) => errors += 1,
                }
            }
        }
        println!("已清理: 释放 {}，删除 {} 个文件{}（索引已过时，请按 F5 重建）",
            human_size(freed), deleted, if errors > 0 { format!("，跳过/无权限 {}", errors) } else { String::new() });
    } else {
        println!("（预览模式：加 --clean 才会真正删除）");
    }
}

// ------------------------------------------------------------------ main

fn usage() {
    println!("pcl — ProtectCleaner core (Rust): 文件索引 + Everything 式查询\n");
    println!("用法:");
    println!("  pcl index [--root <目录>]... [--threads N]    建立/更新文件索引（默认当前盘用户主目录所在盘）");
    println!("  pcl query \"<表达式>\" [--sort size|name|date|path] [--desc] [--limit N] [--json] [--stats]");
    println!("  pcl info                                      显示索引统计");
    println!("  pcl serve                                     常驻查询服务（stdin 每行: sort<TAB>desc<TAB>limit<TAB>query，stdout 返回 JSON 行）");
    println!("  pcl dup [--min <大小>] [--limit N]            查找重复文件（大小 + 首尾 32KB 指纹）");
    println!("  pcl space [--limit N] [--depth D]             目录空间占用 Top（按索引聚合，默认深度 2）");
    println!("  pcl junk [--clean] [--min <大小>]             垃圾清理（按索引匹配临时/缓存/日志/转储，--clean 才删除）");
    println!("  pcl help | --version\n");
    println!("查询语法示例:");
    println!("  ext:log;tmp           扩展名过滤        size:>100MB     大小过滤（> < >= <= .. 区间）");
    println!("  name:report           仅文件名包含      path:download   仅路径包含");
    println!("  date:today|week|month 修改时间过滤      date:>2026-01-01 指定日期之后");
    println!("  is:file | is:dir      类型过滤          !词 或 -词      排除");
    println!("  \"foo bar\"             任意词（名称/路径包含，AND）\n");
    println!("示例:");
    println!("  pcl index --root C:\\Users\\Gorlan");
    println!("  pcl query \"ext:zip size:>50MB\" --sort size --desc --limit 20");
    println!("  pcl query \"name:cache date:week\" --json");
}

fn main() {
    let args: Vec<String> = env::args().skip(1).collect();
    if args.is_empty() || args[0] == "help" || args[0] == "--help" || args[0] == "-h" {
        usage();
        return;
    }
    if args[0] == "--version" || args[0] == "-V" {
        println!("pcl {}", env!("CARGO_PKG_VERSION"));
        return;
    }
    match args[0].as_str() {
        "index" => cmd_index(&args[1..]),
        "query" => cmd_query(&args[1..]),
        "info" => cmd_info(),
        "serve" => cmd_serve(),
        "dup" => cmd_dup(&args[1..]),
        "space" => cmd_space(&args[1..]),
        "junk" => cmd_junk(&args[1..]),
        other => { eprintln!("未知命令: {}（用 pcl help 查看用法）", other); std::process::exit(2); }
    }
}

fn default_root() -> PathBuf {
    let home = env::var("USERPROFILE").or_else(|_| env::var("HOME")).unwrap_or_else(|_| ".".to_string());
    let p = PathBuf::from(&home);
    #[cfg(windows)]
    {
        if let Some(pre) = p.components().next() {
            let s = pre.as_os_str().to_string_lossy().to_string();
            if s.len() >= 2 && s.ends_with(':') {
                return PathBuf::from(format!("{}\\", s));
            }
        }
        return PathBuf::from("C:\\");
    }
    #[cfg(not(windows))]
    { p }
}

fn run_query_json(idx: &Index, expr: &str, sort: &str, desc: bool, limit: usize) -> String {
    let t0 = Instant::now();
    let q = parse_query(expr);
    let mut hits: Vec<&Entry> = idx.entries.iter().filter(|e| matches(e, &q)).collect();
    match sort {
        "size" => hits.sort_by(|a, b| a.size.cmp(&b.size).then_with(|| a.rel.cmp(&b.rel))),
        "date" => hits.sort_by(|a, b| a.mtime.cmp(&b.mtime).then_with(|| a.rel.cmp(&b.rel))),
        "path" => hits.sort_by(|a, b| a.rel.cmp(&b.rel)),
        _ => hits.sort_by(|a, b| {
            let an = a.rel.rsplit(['\\', '/']).next().unwrap_or(&a.rel).to_lowercase();
            let bn = b.rel.rsplit(['\\', '/']).next().unwrap_or(&b.rel).to_lowercase();
            an.cmp(&bn).then_with(|| a.rel.cmp(&b.rel))
        }),
    }
    if desc { hits.reverse(); }
    let total = hits.len();
    let total_size: u64 = hits.iter().filter(|e| !e.is_dir).map(|e| e.size).sum();
    if limit > 0 && hits.len() > limit { hits.truncate(limit); }
    let elapsed = t0.elapsed();
    let roots: Vec<&str> = idx.root.split(';').collect();
    let full = |rel: &str| -> String {
        if rel.len() > 1 && rel.as_bytes()[1] == b':' { rel.to_string() }
        else {
            let r = roots.first().copied().unwrap_or("");
            format!("{}{}{}", r.trim_end_matches(['\\', '/']), std::path::MAIN_SEPARATOR, rel)
        }
    };
    let mut out = String::with_capacity(256 + hits.len() * 160);
    out.push_str(&format!("{{\"total\":{},\"totalBytes\":{},\"elapsedMs\":{:.2},\"indexCount\":{},\"items\":[",
        total, total_size, elapsed.as_secs_f64() * 1000.0, idx.entries.len()));
    for (i, e) in hits.iter().enumerate() {
        let name = e.rel.rsplit(['\\', '/']).next().unwrap_or(&e.rel);
        let path = full(&e.rel);
        if i > 0 { out.push(','); }
        out.push_str(&format!("{{\"name\":\"{}\",\"path\":\"{}\",\"size\":{},\"mtime\":{},\"isDir\":{}}}",
            json_escape(name), json_escape(&path), e.size, e.mtime, e.is_dir));
    }
    out.push_str("]}");
    out
}

fn cmd_serve() {
    use std::io::{BufRead, Write};
    let idx = match load_index() {
        Ok(x) => x,
        Err(e) => { eprintln!("未找到索引: {}", e); std::process::exit(1); }
    };
    let stdin = std::io::stdin();
    let stdout = std::io::stdout();
    let mut out = std::io::BufWriter::new(stdout.lock());
    // 首行返回索引统计（供壳初始化状态栏）
    let _ = writeln!(out, "{{\"ready\":true,\"root\":\"{}\",\"indexCount\":{},\"builtAt\":{}}}",
        json_escape(&idx.root), idx.entries.len(), idx.built_at);
    let _ = out.flush();
    for line in stdin.lock().lines() {
        let line = match line { Ok(l) => l, Err(_) => break };
        if line.trim().is_empty() { continue; }
        let parts: Vec<&str> = line.splitn(4, '\t').collect();
        let (sort, desc, limit, expr) = match parts.len() {
            4 => (parts[0], parts[1] == "1", parts[2].parse::<usize>().unwrap_or(500), parts[3]),
            1 => ("name", false, 500usize, parts[0]),
            _ => ("name", false, 500usize, ""),
        };
        let resp = run_query_json(&idx, expr, sort, desc, limit);
        let _ = writeln!(out, "{}", resp);
        let _ = out.flush();
    }
}

fn cmd_index(args: &[String]) {
    let mut roots: Vec<PathBuf> = Vec::new();
    let mut threads = std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4).min(8);
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--root" | "-r" => {
                if i + 1 < args.len() { roots.push(PathBuf::from(&args[i + 1])); i += 2; } else { i += 1; }
            }
            "--threads" => {
                if i + 1 < args.len() { threads = args[i + 1].parse().unwrap_or(threads); i += 2; } else { i += 1; }
            }
            other => { if !other.starts_with('-') { roots.push(PathBuf::from(other)); } i += 1; }
        }
    }
    if roots.is_empty() { roots.push(default_root()); }
    roots = roots.into_iter().map(|r| {
        let c = fs::canonicalize(&r).unwrap_or(r);
        let s = c.to_string_lossy().to_string();
        let s = s.strip_prefix(r"\\?\").unwrap_or(&s).to_string();
        PathBuf::from(s)
    }).collect();
    println!("索引目录: {}", roots.iter().map(|r| r.to_string_lossy().to_string()).collect::<Vec<_>>().join(", "));
    let t0 = Instant::now();
    let idx = build_index(&roots, threads);
    let dt = t0.elapsed();
    let files = idx.entries.iter().filter(|e| !e.is_dir).count();
    let dirs = idx.entries.len() - files;
    let total: u64 = idx.entries.iter().filter(|e| !e.is_dir).map(|e| e.size).sum();
    match save_index(&idx) {
        Ok(_) => {}
        Err(e) => { eprintln!("保存索引失败: {}", e); std::process::exit(1); }
    }
    let ip = index_path();
    let isz = fs::metadata(&ip).map(|m| m.len()).unwrap_or(0);
    println!("索引完成: {} 个文件, {} 个目录, 共 {}  ({:.2?}, 线程 {})",
        files, dirs, human_size(total), dt, threads);
    println!("索引文件: {} ({})", ip.display(), human_size(isz));
}

fn cmd_info() {
    match load_index() {
        Ok(idx) => {
            let files = idx.entries.iter().filter(|e| !e.is_dir).count();
            let dirs = idx.entries.len() - files;
            let total: u64 = idx.entries.iter().filter(|e| !e.is_dir).map(|e| e.size).sum();
            println!("索引根: {}", idx.root);
            println!("建立时间: {}", format_local_time(idx.built_at));
            println!("条目: {} 文件, {} 目录 ({})", files, dirs, human_size(total));
            println!("索引文件: {} ({})", index_path().display(),
                human_size(fs::metadata(index_path()).map(|m| m.len()).unwrap_or(0)));
        }
        Err(e) => { eprintln!("未找到索引（先运行 pcl index）: {}", e); std::process::exit(1); }
    }
}

fn cmd_query(args: &[String]) {
    let mut expr = String::new();
    let mut sort = "name".to_string();
    let mut desc = false;
    let mut limit: usize = 0;
    let mut json = false;
    let mut stats = false;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--sort" | "-s" => { if i + 1 < args.len() { sort = args[i + 1].clone(); i += 2; } else { i += 1; } }
            "--desc" => { desc = true; i += 1; }
            "--limit" | "-n" => { if i + 1 < args.len() { limit = args[i + 1].parse().unwrap_or(0); i += 2; } else { i += 1; } }
            "--json" => { json = true; i += 1; }
            "--stats" => { stats = true; i += 1; }
            other => { if expr.is_empty() { expr = other.to_string(); } else { expr.push(' '); expr.push_str(other); } i += 1; }
        }
    }
    let idx = match load_index() {
        Ok(x) => x,
        Err(e) => { eprintln!("未找到索引（先运行 pcl index）: {}", e); std::process::exit(1); }
    };
    let t0 = Instant::now();
    let q = parse_query(&expr);
    let mut hits: Vec<&Entry> = idx.entries.iter().filter(|e| matches(e, &q)).collect();
    match sort.as_str() {
        "size" => hits.sort_by(|a, b| a.size.cmp(&b.size).then_with(|| a.rel.cmp(&b.rel))),
        "date" => hits.sort_by(|a, b| a.mtime.cmp(&b.mtime).then_with(|| a.rel.cmp(&b.rel))),
        "path" => hits.sort_by(|a, b| a.rel.cmp(&b.rel)),
        _ => hits.sort_by(|a, b| {
            let an = a.rel.rsplit(['\\', '/']).next().unwrap_or(&a.rel).to_lowercase();
            let bn = b.rel.rsplit(['\\', '/']).next().unwrap_or(&b.rel).to_lowercase();
            an.cmp(&bn).then_with(|| a.rel.cmp(&b.rel))
        }),
    }
    if desc { hits.reverse(); }
    let total_matches = hits.len();
    let total_size: u64 = hits.iter().filter(|e| !e.is_dir).map(|e| e.size).sum();
    if limit > 0 && hits.len() > limit { hits.truncate(limit); }
    let elapsed = t0.elapsed();
    let roots: Vec<&str> = idx.root.split(';').collect();
    let full = |rel: &str| -> String {
        let r = roots.first().copied().unwrap_or("");
        if rel.contains(':') && (rel.len() > 1 && rel.as_bytes()[1] == b':') { rel.to_string() }
        else { format!("{}{}", r.trim_end_matches(['\\', '/']), format!("{}{}", std::path::MAIN_SEPARATOR, rel)) }
    };
    if json {
        println!("{{\"total\":{},\"totalBytes\":{},\"elapsedMs\":{:.2},\"items\":[", total_matches, total_size, elapsed.as_secs_f64() * 1000.0);
        for (i, e) in hits.iter().enumerate() {
            let comma = if i + 1 < hits.len() { "," } else { "" };
            println!("  {{\"name\":\"{}\",\"path\":\"{}\",\"size\":{},\"mtime\":{},\"isDir\":{}}}{}",
                json_escape(e.rel.rsplit(['\\', '/']).next().unwrap_or(&e.rel)),
                json_escape(&full(&e.rel)), e.size, e.mtime, e.is_dir, comma);
        }
        println!("]}}");
        return;
    }
    println!("{:>10}  {:<16}  {:<28}  {}", "大小", "修改时间", "名称", "路径");
    println!("{}", "-".repeat(100));
    for e in &hits {
        let name = e.rel.rsplit(['\\', '/']).next().unwrap_or(&e.rel);
        let path = full(&e.rel);
        let dir = path.strip_suffix(name).unwrap_or("").trim_end_matches(std::path::MAIN_SEPARATOR);
        let size_s = if e.is_dir { "<DIR>".to_string() } else { human_size(e.size) };
        println!("{:>10}  {:<16}  {:<28}  {}", size_s, format_local_time(e.mtime), name, dir);
    }
    println!("{}", "-".repeat(100));
    println!("匹配 {} 项（共 {}），耗时 {:.2} ms{}", total_matches, human_size(total_size),
        elapsed.as_secs_f64() * 1000.0, if stats { format!("，索引 {} 项", idx.entries.len()) } else { String::new() });
    if limit > 0 && total_matches > hits.len() {
        println!("（仅显示前 {} 项，可用 --limit 调整）", hits.len());
    }
}
