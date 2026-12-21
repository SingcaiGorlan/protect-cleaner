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
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const MAGIC: &[u8; 8] = b"PCLIDX03";

#[derive(Clone)]
struct Entry {
    rel: String,
    size: u64,
    mtime: u64,
    ctime: u64,
    atime: u64,
    is_dir: bool,
    attrs: u32,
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
                            let ctime = md.created().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_secs()).unwrap_or(mtime);
                            let atime = md.accessed().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_secs()).unwrap_or(mtime);
                            let size = if is_dir { 0 } else { md.len() };
                            #[cfg(windows)]
                            let attrs = { use std::os::windows::fs::MetadataExt; md.file_attributes() };
                            #[cfg(not(windows))]
                            let attrs = if is_dir { 0x10u32 } else { 0u32 };
                            local.push(Entry { rel, size, mtime, ctime, atime, is_dir, attrs });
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
    // 先写临时文件再原子重命名，避免 serve/watch 读到半截索引
    let tmp = p.with_extension("pcidx.tmp");
    {
        let f = File::create(&tmp)?;
        let mut w = BufWriter::new(f);
        w.write_all(MAGIC)?;
        w.write_all(&idx.built_at.to_le_bytes())?;
        write_str(&mut w, &idx.root)?;
        w.write_all(&(idx.entries.len() as u64).to_le_bytes())?;
        for e in &idx.entries {
            w.write_all(&[if e.is_dir { 1u8 } else { 0u8 }])?;
            w.write_all(&e.size.to_le_bytes())?;
            w.write_all(&e.mtime.to_le_bytes())?;
            w.write_all(&e.ctime.to_le_bytes())?;
            w.write_all(&e.atime.to_le_bytes())?;
            w.write_all(&e.attrs.to_le_bytes())?;
            write_str(&mut w, &e.rel)?;
        }
        w.flush()?;
    }
    fs::rename(&tmp, &p)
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
    if &magic != MAGIC { return Err(std::io::Error::new(std::io::ErrorKind::InvalidData, "索引格式已升级，请重建索引（pcl index 或 F5）")); }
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
        r.read_exact(&mut s8)?;
        let ctime = u64::from_le_bytes(s8);
        r.read_exact(&mut s8)?;
        let atime = u64::from_le_bytes(s8);
        let mut a4 = [0u8; 4];
        r.read_exact(&mut a4)?;
        let attrs = u32::from_le_bytes(a4);
        let rel = read_str(&mut r)?;
        entries.push(Entry { rel, size, mtime, ctime, atime, is_dir: t[0] == 1, attrs });
    }
    Ok(Index { root, built_at, entries })
}

// ------------------------------------------------------------------ query engine (Everything-compatible core)

#[derive(Clone)]
enum RNode {
    Ch(char), Any, Class(Vec<(char, char)>, bool), Start, End,
    Seq(Vec<RNode>), Alt(Vec<RNode>), Rep(Box<RNode>, usize, Option<usize>),
}

struct RParser { p: Vec<char>, i: usize }

impl RParser {
    fn new(s: &str) -> Self { RParser { p: s.chars().collect(), i: 0 } }
    fn peek(&self) -> Option<char> { self.p.get(self.i).copied() }
    fn bump(&mut self) -> Option<char> { let c = self.peek(); if c.is_some() { self.i += 1; } c }
    fn parse_alt(&mut self) -> Vec<RNode> {
        let mut alts: Vec<Vec<RNode>> = vec![self.parse_seq()];
        while self.peek() == Some('|') { self.i += 1; alts.push(self.parse_seq()); }
        if alts.len() == 1 { alts.pop().unwrap() } else { vec![RNode::Alt(alts.into_iter().map(RNode::Seq).collect())] }
    }
    fn parse_seq(&mut self) -> Vec<RNode> {
        let mut nodes = Vec::new();
        while let Some(c) = self.peek() {
            if c == '|' || c == ')' { break; }
            if let Some(n) = self.parse_atom() { nodes.push(self.parse_quant(n)); }
        }
        nodes
    }
    fn parse_quant(&mut self, node: RNode) -> RNode {
        match self.peek() {
            Some('*') => { self.i += 1; self.parse_quant(RNode::Rep(Box::new(node), 0, None)) }
            Some('+') => { self.i += 1; self.parse_quant(RNode::Rep(Box::new(node), 1, None)) }
            Some('?') => { self.i += 1; self.parse_quant(RNode::Rep(Box::new(node), 0, Some(1))) }
            Some('{') => {
                let save = self.i;
                self.i += 1;
                let mut a = String::new();
                while let Some(c) = self.peek() { if c.is_ascii_digit() { a.push(c); self.i += 1; } else { break; } }
                let mut b: Option<String> = None;
                if self.peek() == Some(',') {
                    self.i += 1;
                    let mut t = String::new();
                    while let Some(c) = self.peek() { if c.is_ascii_digit() { t.push(c); self.i += 1; } else { break; } }
                    b = Some(t);
                }
                if self.peek() == Some('}') && !a.is_empty() {
                    self.i += 1;
                    let min: usize = a.parse().unwrap_or(0);
                    let max = match b { Some(t) if t.is_empty() => None, Some(t) => t.parse().ok(), None => Some(min) };
                    return RNode::Rep(Box::new(node), min, max);
                } else { self.i = save; }
                node
            }
            _ => node,
        }
    }
    fn parse_atom(&mut self) -> Option<RNode> {
        let c = self.bump()?;
        match c {
            '^' => Some(RNode::Start),
            '$' => Some(RNode::End),
            '.' => Some(RNode::Any),
            '(' => {
                let mut inner = self.parse_alt();
                if self.peek() == Some(')') { self.i += 1; }
                if inner.len() == 1 { Some(inner.pop().unwrap()) } else { Some(RNode::Seq(inner)) }
            }
            '[' => Some(self.parse_class()),
            '\\' => {
                let d = self.bump()?;
                Some(match d {
                    'd' => RNode::Class(vec![('0', '9')], false),
                    'D' => RNode::Class(vec![('0', '9')], true),
                    'w' => RNode::Class(vec![('a', 'z'), ('A', 'Z'), ('0', '9'), ('_', '_')], false),
                    'W' => RNode::Class(vec![('a', 'z'), ('A', 'Z'), ('0', '9'), ('_', '_')], true),
                    's' => RNode::Class(vec![(' ', ' '), ('\t', '\t')], false),
                    'S' => RNode::Class(vec![(' ', ' '), ('\t', '\t')], true),
                    'n' => RNode::Ch('\n'),
                    't' => RNode::Ch('\t'),
                    other => RNode::Ch(other),
                })
            }
            other => Some(RNode::Ch(other)),
        }
    }
    fn parse_class(&mut self) -> RNode {
        let mut neg = false;
        if self.peek() == Some('^') { neg = true; self.i += 1; }
        let mut ranges: Vec<(char, char)> = Vec::new();
        while let Some(c) = self.peek() {
            if c == ']' { self.i += 1; break; }
            self.i += 1;
            let ch = if c == '\\' {
                match self.bump() {
                    Some('d') => { ranges.push(('0', '9')); continue; }
                    Some('w') => { ranges.extend([('a', 'z'), ('A', 'Z'), ('0', '9'), ('_', '_')]); continue; }
                    Some('s') => { ranges.extend([(' ', ' '), ('\t', '\t')]); continue; }
                    Some(x) => x,
                    None => break,
                }
            } else { c };
            if self.peek() == Some('-') && self.p.get(self.i + 1).copied() != Some(']') {
                self.i += 1;
                if let Some(end_c) = self.bump() { ranges.push((ch, end_c)); } else { ranges.push((ch, ch)); }
            } else {
                ranges.push((ch, ch));
            }
        }
        RNode::Class(ranges, neg)
    }
}

fn m_seq(nodes: &[RNode], t: &[char], pos: usize, k: &mut dyn FnMut(usize) -> bool) -> bool {
    match nodes.split_first() {
        None => k(pos),
        Some((n, rest)) => m_node(n, t, pos, &mut |p2| m_seq(rest, t, p2, k)),
    }
}

fn m_rep(inner: &RNode, t: &[char], pos: usize, min: usize, max: Option<usize>, count: usize, k: &mut dyn FnMut(usize) -> bool) -> bool {
    let can_more = max.map_or(true, |m| count < m) && count < 64;
    if count >= min {
        if can_more {
            if m_node_c(inner, t, pos, &mut |p2| {
                if p2 == pos { return false; }
                m_rep(inner, t, p2, min, max, count + 1, k)
            }) { return true; }
        }
        return k(pos);
    }
    if can_more {
        return m_node_c(inner, t, pos, &mut |p2| {
            if p2 == pos { return false; }
            m_rep(inner, t, p2, min, max, count + 1, k)
        });
    }
    false
}

fn m_node(n: &RNode, t: &[char], pos: usize, k: &mut dyn FnMut(usize) -> bool) -> bool {
    m_node_c(n, t, pos, k)
}

fn m_node_c(n: &RNode, t: &[char], pos: usize, k: &mut dyn FnMut(usize) -> bool) -> bool {
    match n {
        RNode::Ch(c) => pos < t.len() && t[pos] == *c && k(pos + 1),
        RNode::Any => pos < t.len() && k(pos + 1),
        RNode::Class(ranges, neg) => {
            if pos >= t.len() { return false; }
            let c = t[pos];
            let mut hit = false;
            for (a, b) in ranges { if c >= *a && c <= *b { hit = true; break; } }
            if hit != *neg { k(pos + 1) } else { false }
        }
        RNode::Start => pos == 0 && k(pos),
        RNode::End => pos == t.len() && k(pos),
        RNode::Seq(v) => m_seq(v, t, pos, k),
        RNode::Alt(v) => { for x in v { if m_node_c(x, t, pos, k) { return true; } } false }
        RNode::Rep(inner, min, max) => m_rep(inner, t, pos, *min, *max, 0, k),
    }
}

fn regex_search(nodes: &[RNode], text: &str) -> bool {
    let chars: Vec<char> = text.chars().collect();
    let anchored = matches!(nodes.first(), Some(RNode::Seq(v)) if matches!(v.first(), Some(RNode::Start)) || v.is_empty())
        || matches!(nodes.first(), Some(RNode::Start));
    let max_start = if anchored { 0 } else { chars.len() };
    for start in 0..=max_start {
        if m_seq(nodes, &chars, start, &mut |_| true) { return true; }
    }
    false
}

#[derive(Clone)]
enum TermKind { Text, Name, Path, Ext, Size, DateM, DateC, DateA, IsFile, IsDir, Len, Empty, Regex, Attrib, Content, Dupe, Unique }

#[derive(Clone)]
struct Term {
    kind: TermKind,
    text: String,
    min: u64,
    max: u64,
    nodes: Vec<RNode>,
}

#[derive(Clone)]
enum Expr { Term(Term), And(Vec<Expr>), Or(Vec<Expr>), Not(Box<Expr>) }

#[derive(Clone)]
struct Query {
    root: Expr,
    case_sensitive: bool,
    whole_word: bool,
    dupe_mode: i8, // 0 none, 1 dupe only, 2 unique only
}

fn parse_size(s: &str) -> Option<u64> {
    let up = s.trim().to_uppercase();
    if up.is_empty() { return None; }
    let units = [("TB", 1u64 << 40), ("GB", 1u64 << 30), ("MB", 1u64 << 20), ("KB", 1u64 << 10), ("B", 1u64)];
    let mut num: &str = &up;
    let mut mult: u64 = 1;
    for (u, m) in units {
        if up.ends_with(u) { num = &up[..up.len() - u.len()]; mult = m; break; }
    }
    let v: f64 = num.trim().parse().ok()?;
    if v < 0.0 { return None; }
    Some((v * mult as f64) as u64)
}

fn parse_range(s: &str, p: impl Fn(&str) -> Option<u64>) -> Option<(u64, u64)> {
    let s = s.trim();
    if let Some((a, b)) = s.split_once("..") {
        let lo = p(a).unwrap_or(0);
        let hi = p(b).unwrap_or(u64::MAX);
        return Some((lo, hi));
    }
    let (op, rest) = if let Some(r) = s.strip_prefix(">=") { (">=", r) }
        else if let Some(r) = s.strip_prefix("<=") { ("<=", r) }
        else if let Some(r) = s.strip_prefix('>') { (">", r) }
        else if let Some(r) = s.strip_prefix('<') { ("<", r) }
        else if let Some(r) = s.strip_prefix('=') { ("=", r) }
        else { ("=", s) };
    let v = p(rest)?;
    Some(match op {
        ">" => (v.saturating_add(1), u64::MAX),
        ">=" => (v, u64::MAX),
        "<" => (0, v.saturating_sub(1)),
        "<=" => (0, v),
        _ => (v, v),
    })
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
        "today" => Some(((now / 86400) * 86400) as u64),
        "yesterday" => Some(((now / 86400 - 1) * 86400) as u64),
        "week" => Some(now.saturating_sub(7 * 86400)),
        "month" => Some(now.saturating_sub(30 * 86400)),
        "year" => Some(now.saturating_sub(365 * 86400)),
        _ => {
            let parts: Vec<&str> = s.split('-').collect();
            if parts.len() == 3 {
                let y: i64 = parts[0].parse().ok()?;
                let m: u32 = parts[1].parse().ok()?;
                let d: u32 = parts[2].parse().ok()?;
                Some((days_from_civil(y, m, d) * 86400).max(0) as u64)
            } else { None }
        }
    }
}

#[derive(Clone)]
enum Tok { LP, RP, Or, Not, Term(String) }

fn tokenize(q: &str) -> Vec<Tok> {
    let chars: Vec<char> = q.chars().collect();
    let mut out: Vec<Tok> = Vec::new();
    let mut i = 0;
    while i < chars.len() {
        let c = chars[i];
        if c.is_whitespace() { i += 1; continue; }
        match c {
            '(' | '<' => { out.push(Tok::LP); i += 1; }
            ')' | '>' => { out.push(Tok::RP); i += 1; }
            '|' => { out.push(Tok::Or); i += 1; }
            '!' => { out.push(Tok::Not); i += 1; }
            '"' => {
                i += 1;
                let mut s = String::new();
                while i < chars.len() && chars[i] != '"' { s.push(chars[i]); i += 1; }
                if i < chars.len() { i += 1; }
                if !s.is_empty() { out.push(Tok::Term(s)); }
            }
            '-' if i + 1 < chars.len() && !chars[i + 1].is_ascii_digit() && chars[i + 1] != '.' => {
                out.push(Tok::Not); i += 1;
            }
            _ => {
                let mut s = String::new();
                while i < chars.len() {
                    let ch = chars[i];
                    if ch.is_whitespace() || ch == '(' || ch == ')' || ch == '|' || ch == '!' { break; }
                    if s.is_empty() && (ch == '<' || ch == '>') {
                        let nxt = chars.get(i + 1).copied().unwrap_or(' ');
                        if nxt != '=' && nxt != ' ' { break; }
                    }
                    s.push(ch); i += 1;
                }
                if !s.is_empty() { out.push(Tok::Term(s)); }
            }
        }
    }
    out
}

struct QParser { toks: Vec<Tok>, i: usize, case_sensitive: bool, whole_word: bool }

impl QParser {
    fn peek(&self) -> Option<&Tok> { self.toks.get(self.i) }
    fn parse_or(&mut self) -> Expr {
        let mut parts = vec![self.parse_and()];
        while matches!(self.peek(), Some(Tok::Or)) { self.i += 1; parts.push(self.parse_and()); }
        if parts.len() == 1 { parts.pop().unwrap() } else { Expr::Or(parts) }
    }
    fn parse_and(&mut self) -> Expr {
        let mut parts = Vec::new();
        loop {
            match self.peek() {
                None | Some(Tok::RP) | Some(Tok::Or) => break,
                _ => parts.push(self.parse_unary()),
            }
        }
        if parts.is_empty() { Expr::And(vec![]) }
        else if parts.len() == 1 { parts.pop().unwrap() }
        else { Expr::And(parts) }
    }
    fn parse_unary(&mut self) -> Expr {
        match self.peek().cloned() {
            Some(Tok::Not) => { self.i += 1; Expr::Not(Box::new(self.parse_unary())) }
            Some(Tok::LP) => {
                self.i += 1;
                let e = self.parse_or();
                if matches!(self.peek(), Some(Tok::RP)) { self.i += 1; }
                e
            }
            Some(Tok::Term(t)) => { self.i += 1; self.parse_term(t) }
            Some(Tok::Or) => { self.i += 1; self.parse_and() }
            _ => { self.i += 1; Expr::And(vec![]) }
        }
    }
    fn parse_term(&mut self, raw: String) -> Expr {
        let low = raw.to_lowercase();
        if low == "case:" { self.case_sensitive = true; return Expr::And(vec![]); }
        if low == "whole:" || low == "ww:" { self.whole_word = true; return Expr::And(vec![]); }
        if low == "dupe:" || low == "unique:" { return Expr::And(vec![]); }
        let t = |kind, text: String, min, max| Expr::Term(Term { kind, text, min, max, nodes: Vec::new() });
        if low.starts_with("regex:") {
            let pat = raw[6..].to_string();
            let pat2 = if self.case_sensitive { pat } else { pat.to_lowercase() };
            let mut rp = RParser::new(&pat2);
            let nodes = rp.parse_alt();
            return Expr::Term(Term { kind: TermKind::Regex, text: pat2, min: 0, max: 0, nodes });
        }
        if let Some((k, v)) = raw.split_once(':') {
            let kl = k.to_lowercase();
            match kl.as_str() {
                "ext" => {
                    let exts: Vec<String> = v.split(';').map(|x| x.trim().trim_start_matches('.').to_string()).filter(|x| !x.is_empty()).collect();
                    if !exts.is_empty() {
                        let mut parts: Vec<Expr> = exts.into_iter().map(|e| t(TermKind::Ext, e, 0, 0)).collect();
                        return if parts.len() == 1 { parts.pop().unwrap() } else { Expr::Or(parts) };
                    }
                }
                "size" => { if let Some((lo, hi)) = parse_range(v, parse_size) { return t(TermKind::Size, String::new(), lo, hi); } }
                "name" => return t(TermKind::Name, v.to_string(), 0, 0),
                "path" => return t(TermKind::Path, v.to_string(), 0, 0),
                "date" | "dm" => { if let Some((lo, hi)) = parse_range(v, parse_date) { return t(TermKind::DateM, String::new(), lo, hi); } }
                "dc" => { if let Some((lo, hi)) = parse_range(v, parse_date) { return t(TermKind::DateC, String::new(), lo, hi); } }
                "da" => { if let Some((lo, hi)) = parse_range(v, parse_date) { return t(TermKind::DateA, String::new(), lo, hi); } }
                "is" | "type" => match v.to_lowercase().as_str() {
                    "file" | "files" => return t(TermKind::IsFile, String::new(), 0, 0),
                    "dir" | "folder" | "folders" | "directory" => return t(TermKind::IsDir, String::new(), 0, 0),
                    _ => {}
                },
                "files" => return t(TermKind::IsFile, String::new(), 0, 0),
                "folders" => return t(TermKind::IsDir, String::new(), 0, 0),
                "len" => { if let Some((lo, hi)) = parse_range(v, |x| x.trim().parse::<u64>().ok()) { return t(TermKind::Len, String::new(), lo, hi); } }
                "empty" => return t(TermKind::Empty, String::new(), 0, 0),
                "attrib" | "attributes" => return t(TermKind::Attrib, v.to_string(), 0, 0),
                "content" => return t(TermKind::Content, v.to_string(), 0, 0),
                _ => {}
            }
        }
        t(TermKind::Text, raw, 0, 0)
    }
}

fn parse_query(text: &str, force_case: bool, force_whole: bool, regex_all: bool) -> Query {
    let pre_case = force_case || text.split_whitespace().any(|x| x.eq_ignore_ascii_case("case:"));
    let pre_whole = force_whole || text.split_whitespace().any(|x| x.eq_ignore_ascii_case("whole:") || x.eq_ignore_ascii_case("ww:"));
    if regex_all {
        let pat = text.trim().to_string();
        let pat2 = if pre_case { pat } else { pat.to_lowercase() };
        let nodes = if pat2.is_empty() { vec![] } else { RParser::new(&pat2).parse_alt() };
        let root = if pat2.is_empty() { Expr::And(vec![]) } else {
            Expr::Term(Term { kind: TermKind::Regex, text: pat2, min: 0, max: 0, nodes })
        };
        return Query { root, case_sensitive: pre_case, whole_word: pre_whole, dupe_mode: 0 };
    }
    let mut dupe_mode: i8 = 0;
    for t in text.split_whitespace() {
        if t.eq_ignore_ascii_case("dupe:") { dupe_mode = 1; }
        if t.eq_ignore_ascii_case("unique:") { dupe_mode = 2; }
    }
    let toks = tokenize(text);
    let mut p = QParser { toks, i: 0, case_sensitive: pre_case, whole_word: pre_whole };
    let root = p.parse_or();
    Query { root, case_sensitive: p.case_sensitive, whole_word: p.whole_word, dupe_mode }
}

fn wildcard_match(pat: &str, text: &str) -> bool {
    let p: Vec<char> = pat.chars().collect();
    let t: Vec<char> = text.chars().collect();
    let (mut pi, mut ti) = (0usize, 0usize);
    let (mut star, mut match_i) = (usize::MAX, 0usize);
    while ti < t.len() {
        if pi < p.len() && (p[pi] == '?' || p[pi] == t[ti]) { pi += 1; ti += 1; }
        else if pi < p.len() && p[pi] == '*' { star = pi; match_i = ti; pi += 1; }
        else if star != usize::MAX { pi = star + 1; match_i += 1; ti = match_i; }
        else { return false; }
    }
    while pi < p.len() && p[pi] == '*' { pi += 1; }
    pi == p.len()
}

fn is_word_char(c: char) -> bool { c.is_alphanumeric() || c == '_' }

fn contains_whole(hay: &str, needle: &str) -> bool {
    if needle.is_empty() { return true; }
    let h: Vec<char> = hay.chars().collect();
    let n: Vec<char> = needle.chars().collect();
    if n.len() > h.len() { return false; }
    for start in 0..=h.len() - n.len() {
        if h[start..start + n.len()] == n[..] {
            let before_ok = start == 0 || !is_word_char(h[start - 1]);
            let after_ok = start + n.len() == h.len() || !is_word_char(h[start + n.len()]);
            if before_ok && after_ok { return true; }
        }
    }
    false
}

struct Ev<'a> {
    e: &'a Entry,
    name_o: &'a str,
    rel_o: &'a str,
    name_l: String,
    rel_l: String,
    case_sensitive: bool,
    whole: bool,
    root: &'a str,
}

impl<'a> Ev<'a> {
    fn full_path(&self) -> String {
        if self.rel_o.len() > 1 && self.rel_o.as_bytes()[1] == b':' { self.rel_o.to_string() }
        else { format!("{}{}{}", self.root.trim_end_matches(['\\', '/']), std::path::MAIN_SEPARATOR, self.rel_o) }
    }
}

fn attrib_match(attrs: u32, spec: &str) -> bool {
    for ch in spec.chars() {
        let bit = match ch.to_ascii_uppercase() {
            'R' => 0x1,
            'H' => 0x2,
            'S' => 0x4,
            'D' => 0x10,
            'A' => 0x20,
            'C' => 0x800,
            'E' => 0x4000,
            'I' => 0x2000,
            _ => continue,
        };
        if attrs & bit == 0 { return false; }
    }
    true
}

fn content_match(path: &str, needle_raw: &str, case_sensitive: bool) -> bool {
    let f = match File::open(path) { Ok(f) => f, Err(_) => return false };
    use std::io::Read as _;
    let mut buf = vec![0u8; 2 * 1024 * 1024];
    let mut r = std::io::BufReader::new(f);
    let n = r.read(&mut buf).unwrap_or(0);
    let text = String::from_utf8_lossy(&buf[..n]).to_string();
    let (hay, needle) = if case_sensitive { (text, needle_raw.to_string()) } else { (text.to_lowercase(), needle_raw.to_lowercase()) };
    hay.contains(&needle)
}

fn text_hit(pat_raw: &str, hay_o: &str, hay_l: &str, case_sensitive: bool, whole: bool) -> bool {
    let pat = if case_sensitive { pat_raw.to_string() } else { pat_raw.to_lowercase() };
    let hay = if case_sensitive { hay_o } else { hay_l };
    if pat.contains('*') || pat.contains('?') {
        wildcard_match(&pat, hay)
    } else if whole {
        contains_whole(hay, &pat)
    } else {
        hay.contains(&pat)
    }
}

fn eval(expr: &Expr, ev: &Ev) -> bool {
    match expr {
        Expr::And(v) => v.iter().all(|x| eval(x, ev)),
        Expr::Or(v) => v.iter().any(|x| eval(x, ev)),
        Expr::Not(x) => !eval(x, ev),
        Expr::Term(t) => eval_term(t, ev),
    }
}

fn eval_term(t: &Term, ev: &Ev) -> bool {
    let e = ev.e;
    match t.kind {
        TermKind::Text => text_hit(&t.text, ev.name_o, &ev.name_l, ev.case_sensitive, ev.whole)
            || text_hit(&t.text, ev.rel_o, &ev.rel_l, ev.case_sensitive, ev.whole),
        TermKind::Name => text_hit(&t.text, ev.name_o, &ev.name_l, ev.case_sensitive, ev.whole),
        TermKind::Path => text_hit(&t.text, ev.rel_o, &ev.rel_l, ev.case_sensitive, ev.whole),
        TermKind::Ext => {
            let name = if ev.case_sensitive { ev.name_o } else { &ev.name_l };
            let ext = name.rsplit_once('.').map(|(_, x)| x).unwrap_or("");
            if ev.case_sensitive { ext == t.text } else { ext.eq_ignore_ascii_case(&t.text) }
        }
        TermKind::Size => e.size >= t.min && e.size <= t.max,
        TermKind::DateM => e.mtime >= t.min && e.mtime <= t.max,
        TermKind::DateC => e.ctime >= t.min && e.ctime <= t.max,
        TermKind::DateA => e.atime >= t.min && e.atime <= t.max,
        TermKind::IsFile => !e.is_dir,
        TermKind::IsDir => e.is_dir,
        TermKind::Len => {
            let n = ev.name_o.chars().count() as u64;
            n >= t.min && n <= t.max
        }
        TermKind::Empty => !e.is_dir && e.size == 0,
        TermKind::Regex => {
            if ev.case_sensitive {
                regex_search(&t.nodes, ev.name_o) || regex_search(&t.nodes, ev.rel_o)
            } else {
                regex_search(&t.nodes, &ev.name_l) || regex_search(&t.nodes, &ev.rel_l)
            }
        }
        TermKind::Attrib => attrib_match(e.attrs, &t.text),
        TermKind::Content => {
            if e.is_dir || e.size == 0 || e.size > 16 * 1024 * 1024 { return false; }
            content_match(&ev.full_path(), &t.text, ev.case_sensitive)
        }
        TermKind::Dupe | TermKind::Unique => true,
    }
}

fn entry_matches(e: &Entry, q: &Query, root: &str) -> bool {
    let name_o = e.rel.rsplit(['\\', '/']).next().unwrap_or(&e.rel);
    let name_l = if q.case_sensitive { String::new() } else { name_o.to_lowercase() };
    let rel_l = if q.case_sensitive { String::new() } else { e.rel.to_lowercase() };
    let ev = Ev {
        e,
        name_o,
        rel_o: &e.rel,
        name_l,
        rel_l,
        case_sensitive: q.case_sensitive,
        whole: q.whole_word,
        root,
    };
    eval(&q.root, &ev)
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

// ------------------------------------------------------------------ EFU 导出（Everything File List）

fn csv_quote(s: &str) -> String {
    if s.contains(',') || s.contains('"') || s.contains('\n') || s.contains('\r') {
        format!("\"{}\"", s.replace('"', "\"\""))
    } else {
        s.to_string()
    }
}

fn to_filetime(unix: u64) -> u64 {
    (unix + 11_644_473_600).saturating_mul(10_000_000)
}

fn cmd_efu(args: &[String]) {
    let mut out_path = String::new();
    let mut force_case = false;
    let mut force_whole = false;
    let mut regex_all = false;
    let mut expr_parts: Vec<String> = Vec::new();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--case" => { force_case = true; i += 1; }
            "--whole" => { force_whole = true; i += 1; }
            "--regex" => { regex_all = true; i += 1; }
            other => {
                if out_path.is_empty() && !other.starts_with('-') { out_path = other.to_string(); }
                else { expr_parts.push(other.to_string()); }
                i += 1;
            }
        }
    }
    let expr = expr_parts.join(" ");
    if out_path.is_empty() {
        eprintln!("用法: pcl efu <out.efu> [--case --whole --regex] \"<查询表达式>\"");
        std::process::exit(2);
    }
    let idx = match load_index() { Ok(x) => x, Err(e) => { eprintln!("未找到索引（先运行 pcl index）: {}", e); std::process::exit(1); } };
    let q = parse_query(&expr, force_case, force_whole, regex_all);
    let hits0: Vec<&Entry> = idx.entries.iter().filter(|e| entry_matches(e, &q, &idx.root)).collect();
    let mut hits: Vec<&Entry> = apply_dupe(&idx, &q, hits0);
    hits.sort_by(|a, b| a.rel.cmp(&b.rel));
    let roots: Vec<&str> = idx.root.split(';').collect();
    let full = |rel: &str| -> String {
        if rel.len() > 1 && rel.as_bytes()[1] == b':' { rel.to_string() }
        else { format!("{}{}{}", roots.first().copied().unwrap_or("").trim_end_matches(['\\', '/']), std::path::MAIN_SEPARATOR, rel) }
    };
    let f = match File::create(&out_path) { Ok(f) => f, Err(e) => { eprintln!("无法创建 {}: {}", out_path, e); std::process::exit(1); } };
    let mut w = BufWriter::new(f);
    if writeln!(w, "Filename,Size,Date Modified,Date Created,Attributes").is_err() { eprintln!("写入失败"); std::process::exit(1); }
    for e in &hits {
        let line = format!("{},{},{},{},{}", csv_quote(&full(&e.rel)), e.size, to_filetime(e.mtime), to_filetime(e.ctime), e.attrs);
        if writeln!(w, "{}", line).is_err() { eprintln!("写入失败"); std::process::exit(1); }
    }
    let _ = w.flush();
    println!("已导出 {} 项到 {}", hits.len(), out_path);
}

// ------------------------------------------------------------------ HTTP 查询服务（ETP 替代）

fn http_url_decode(s: &str) -> String {
    let b = s.as_bytes();
    let mut out: Vec<u8> = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        match b[i] {
            b'%' if i + 2 < b.len() => {
                match std::str::from_utf8(&b[i + 1..i + 3]).ok().and_then(|h| u8::from_str_radix(h, 16).ok()) {
                    Some(hex) => { out.push(hex); i += 3; }
                    None => { out.push(b[i]); i += 1; }
                }
            }
            b'+' => { out.push(b' '); i += 1; }
            c => { out.push(c); i += 1; }
        }
    }
    String::from_utf8_lossy(&out).to_string()
}

fn parse_params(query: &str) -> std::collections::HashMap<String, String> {
    let mut m = std::collections::HashMap::new();
    for pair in query.split('&') {
        if let Some((k, v)) = pair.split_once('=') {
            m.insert(k.to_string(), http_url_decode(v));
        }
    }
    m
}

fn cmd_http(args: &[String]) {
    let mut port: u16 = 8765;
    let mut bind = "127.0.0.1".to_string();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--port" | "-p" if i + 1 < args.len() => { port = args[i + 1].parse().unwrap_or(port); i += 2; }
            "--bind" | "-b" if i + 1 < args.len() => { bind = args[i + 1].clone(); i += 2; }
            _ => i += 1,
        }
    }
    let path = index_path();
    let mut idx = match load_index() { Ok(x) => x, Err(e) => { eprintln!("未找到索引（先运行 pcl index）: {}", e); std::process::exit(1); } };
    let mut last_mtime = fs::metadata(&path).and_then(|m| m.modified()).ok();
    let listener = match std::net::TcpListener::bind((bind.as_str(), port)) {
        Ok(l) => l,
        Err(e) => { eprintln!("监听失败: {}", e); std::process::exit(1); }
    };
    println!("pcl http 已启动: http://{}:{}/search?q=... （GET /search 与 /info，Ctrl+C 退出）", bind, port);
    for stream in listener.incoming() {
        let mut stream = match stream { Ok(s) => s, Err(_) => continue };
        if let Ok(md) = fs::metadata(&path) {
            if let Ok(mt) = md.modified() {
                if last_mtime.map_or(true, |l| l != mt) {
                    if let Ok(ix) = load_index() { idx = ix; }
                    last_mtime = Some(mt);
                }
            }
        }
        let _ = stream.set_read_timeout(Some(Duration::from_secs(3)));
        let mut req: Vec<u8> = Vec::new();
        let mut tmp = [0u8; 4096];
        loop {
            match stream.read(&mut tmp) {
                Ok(0) => break,
                Ok(n) => {
                    req.extend_from_slice(&tmp[..n]);
                    if req.windows(4).any(|w| w == b"\r\n\r\n") || req.len() > 64 * 1024 { break; }
                }
                Err(_) => break,
            }
        }
        let text = String::from_utf8_lossy(&req).to_string();
        let first_line = text.lines().next().unwrap_or("");
        let mut parts = first_line.split_whitespace();
        let _method = parts.next().unwrap_or("");
        let target = parts.next().unwrap_or("/");
        let (path_part, query) = target.split_once('?').unwrap_or((target, ""));
        let params = parse_params(query);
        let body = match path_part {
            "/search" | "/" => {
                let q = params.get("q").cloned().unwrap_or_default();
                let sort = params.get("sort").cloned().unwrap_or_else(|| "name".to_string());
                let desc = params.get("desc").map(|s| s == "1" || s.eq_ignore_ascii_case("true")).unwrap_or(false);
                let limit = params.get("limit").and_then(|s| s.parse::<usize>().ok()).unwrap_or(500);
                let flags_str = params.get("flags").cloned().unwrap_or_default();
                let foldersize = params.get("foldersize").map(|s| s == "1" || s.eq_ignore_ascii_case("true")).unwrap_or(false) || flags_str.contains('f');
                let query_obj = parse_query(&q, flags_str.contains('c'), flags_str.contains('w'), flags_str.contains('r'));
                run_query_json(&idx, &q, &sort, desc, limit, &query_obj, foldersize)
            }
            "/info" => format!("{{\"root\":\"{}\",\"indexCount\":{},\"builtAt\":{}}}", json_escape(&idx.root), idx.entries.len(), idx.built_at),
            _ => "{\"error\":\"not found\"}".to_string(),
        };
        let resp = format!("HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}", body.len(), body);
        let _ = stream.write_all(resp.as_bytes());
    }
}

// ------------------------------------------------------------------ 实时监控（Windows ReadDirectoryChangesW）

#[cfg(windows)]
const FILE_LIST_DIRECTORY: u32 = 0x0001;
#[cfg(windows)]
const FILE_SHARE_RWX: u32 = 0x1 | 0x2 | 0x4;
#[cfg(windows)]
const OPEN_EXISTING: u32 = 3;
#[cfg(windows)]
const FILE_FLAG_BACKUP_SEMANTICS: u32 = 0x02000000;
#[cfg(windows)]
const FILE_NOTIFY_FILTER: u32 = 0x1 | 0x2 | 0x4 | 0x8 | 0x10 | 0x40;
#[cfg(windows)]
const FILE_ACTION_ADDED: u32 = 0x1;
#[cfg(windows)]
const FILE_ACTION_REMOVED: u32 = 0x2;
#[cfg(windows)]
const FILE_ACTION_MODIFIED: u32 = 0x3;
#[cfg(windows)]
const FILE_ACTION_RENAMED_OLD_NAME: u32 = 0x4;
#[cfg(windows)]
const FILE_ACTION_RENAMED_NEW_NAME: u32 = 0x5;

#[cfg(windows)]
#[link(name = "kernel32")]
extern "system" {
    fn CreateFileW(lpFileName: *const u16, dwDesiredAccess: u32, dwShareMode: u32, lpSecurityAttributes: *mut u8,
        dwCreationDisposition: u32, dwFlagsAndAttributes: u32, hTemplateFile: *mut u8) -> *mut u8;
    fn ReadDirectoryChangesW(hDirectory: *mut u8, lpBuffer: *mut u8, nBufferLength: u32, bWatchSubtree: i32,
        dwNotifyFilter: u32, lpBytesReturned: *mut u32, lpOverlapped: *mut u8, lpCompletionRoutine: *mut u8) -> i32;
    fn CloseHandle(hObject: *mut u8) -> i32;
    fn GetLastError() -> u32;
}

#[cfg(windows)]
enum WatchEvent { Change { root: PathBuf, action: u32, rel: String }, Rebuild }

#[cfg(windows)]
fn parse_notifications(buf: &[u8]) -> Vec<(u32, String)> {
    let mut out = Vec::new();
    let mut off = 0usize;
    loop {
        if off + 12 > buf.len() { break; }
        let next = u32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]]) as usize;
        let action = u32::from_le_bytes([buf[off + 4], buf[off + 5], buf[off + 6], buf[off + 7]]);
        let len = u32::from_le_bytes([buf[off + 8], buf[off + 9], buf[off + 10], buf[off + 11]]) as usize;
        let data_start = off + 12;
        let data_end = data_start + len.min(buf.len().saturating_sub(data_start));
        let units: Vec<u16> = buf[data_start..data_end].chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
        out.push((action, String::from_utf16_lossy(&units)));
        if next == 0 { break; }
        off += next;
    }
    out
}

#[cfg(windows)]
fn watch_join(root: &Path, rel: &str) -> PathBuf {
    let mut p = root.to_path_buf();
    for part in rel.split(['\\', '/']) { p.push(part); }
    p
}

#[cfg(windows)]
fn watch_entry(root: &Path, rel: &str) -> Option<Entry> {
    let full = watch_join(root, rel);
    let md = fs::symlink_metadata(&full).ok()?;
    let is_dir = md.is_dir();
    let size = if is_dir { 0 } else { md.len() };
    let mtime = md.modified().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_secs()).unwrap_or(0);
    let ctime = md.created().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_secs()).unwrap_or(mtime);
    let atime = md.accessed().ok().and_then(|t| t.duration_since(UNIX_EPOCH).ok()).map(|d| d.as_secs()).unwrap_or(mtime);
    use std::os::windows::fs::MetadataExt;
    let attrs = md.file_attributes();
    Some(Entry { rel: rel.to_string(), size, mtime, ctime, atime, is_dir, attrs })
}

#[cfg(windows)]
fn watch_apply(idx: &mut Index, root: &Path, rel: &str, action: u32) {
    match action {
        FILE_ACTION_REMOVED | FILE_ACTION_RENAMED_OLD_NAME => {
            idx.entries.retain(|e| e.rel != rel);
        }
        FILE_ACTION_ADDED | FILE_ACTION_RENAMED_NEW_NAME | FILE_ACTION_MODIFIED => {
            if let Some(ent) = watch_entry(root, rel) {
                if let Some(slot) = idx.entries.iter_mut().find(|e| e.rel == rel) { *slot = ent; }
                else { idx.entries.push(ent); }
            }
        }
        _ => {}
    }
}

#[cfg(windows)]
fn watch_thread(root: PathBuf, events: Arc<(Mutex<Vec<WatchEvent>>, Condvar)>) {
    use std::os::windows::ffi::OsStrExt;
    let wide: Vec<u16> = root.as_os_str().encode_wide().chain(Some(0)).collect();
    let h = unsafe {
        CreateFileW(wide.as_ptr(), FILE_LIST_DIRECTORY, FILE_SHARE_RWX, std::ptr::null_mut(),
            OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, std::ptr::null_mut())
    };
    if h.is_null() || h == usize::MAX as *mut u8 {
        eprintln!("watch: 无法打开目录 {}", root.display());
        return;
    }
    let mut buf = vec![0u8; 64 * 1024];
    loop {
        let mut bytes: u32 = 0;
        let ok = unsafe {
            ReadDirectoryChangesW(h, buf.as_mut_ptr(), buf.len() as u32, 1, FILE_NOTIFY_FILTER, &mut bytes,
                std::ptr::null_mut(), std::ptr::null_mut())
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            if err == 0x26 { // ERROR_NOTIFY_ENUM_DIR：缓冲区溢出
                let (lock, cvar) = &*events;
                lock.lock().unwrap().push(WatchEvent::Rebuild);
                cvar.notify_all();
                continue;
            }
            break;
        }
        let recs = parse_notifications(&buf[..bytes as usize]);
        if !recs.is_empty() {
            let (lock, cvar) = &*events;
            let mut g = lock.lock().unwrap();
            for (action, rel) in recs {
                if rel.is_empty() { continue; }
                g.push(WatchEvent::Change { root: root.clone(), action, rel });
            }
            cvar.notify_all();
        }
    }
    unsafe { CloseHandle(h); }
}

#[cfg(windows)]
fn watch_impl(args: &[String]) {
    let mut roots: Vec<PathBuf> = Vec::new();
    let threads = std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4).min(8);
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--root" | "-r" if i + 1 < args.len() => { roots.push(PathBuf::from(&args[i + 1])); i += 2; }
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
    let root_str = roots.iter().map(|r| r.to_string_lossy().to_string()).collect::<Vec<_>>().join(";");
    let idx = match load_index() {
        Ok(x) if x.root == root_str => x,
        _ => {
            println!("索引根不匹配或不存在，正在重建…");
            let ix = build_index(&roots, threads);
            if let Err(e) = save_index(&ix) { eprintln!("保存索引失败: {}", e); }
            ix
        }
    };
    let idx = Arc::new(Mutex::new(idx));
    let events: Arc<(Mutex<Vec<WatchEvent>>, Condvar)> = Arc::new((Mutex::new(Vec::new()), Condvar::new()));
    {
        let idx = Arc::clone(&idx);
        let events = Arc::clone(&events);
        let roots_c = roots.clone();
        std::thread::spawn(move || {
            let mut last_change;
            loop {
                let batch: Vec<WatchEvent> = {
                    let mut g = events.0.lock().unwrap();
                    while g.is_empty() { g = events.1.wait(g).unwrap(); }
                    std::mem::take(&mut *g)
                };
                last_change = Instant::now();
                let mut rebuild = false;
                {
                    let mut ix = idx.lock().unwrap();
                    for ev in &batch {
                        match ev {
                            WatchEvent::Change { root, action, rel } => watch_apply(&mut ix, root, rel, *action),
                            WatchEvent::Rebuild => { rebuild = true; }
                        }
                    }
                }
                // 防抖：静默 2s 后写盘
                loop {
                    std::thread::sleep(Duration::from_millis(300));
                    let extra: Vec<WatchEvent> = {
                        let mut g = events.0.lock().unwrap();
                        std::mem::take(&mut *g)
                    };
                    if !extra.is_empty() {
                        last_change = Instant::now();
                        let mut ix = idx.lock().unwrap();
                        for ev in &extra {
                            match ev {
                                WatchEvent::Change { root, action, rel } => watch_apply(&mut ix, root, rel, *action),
                                WatchEvent::Rebuild => { rebuild = true; }
                            }
                        }
                        continue;
                    }
                    if last_change.elapsed() >= Duration::from_secs(2) { break; }
                }
                if rebuild {
                    println!("检测到变更溢出，正在全量重建索引…");
                    let newidx = build_index(&roots_c, threads);
                    let mut ix = idx.lock().unwrap();
                    *ix = newidx;
                }
                {
                    let mut ix = idx.lock().unwrap();
                    ix.entries.sort_by(|a, b| a.rel.cmp(&b.rel));
                    ix.built_at = unix_now();
                    match save_index(&ix) {
                        Ok(_) => println!("索引已更新（{} 项）", ix.entries.len()),
                        Err(e) => eprintln!("保存索引失败: {}", e),
                    }
                }
            }
        });
    }
    println!("实时监控已启动，监视: {}（Ctrl+C 退出）", roots.iter().map(|r| r.to_string_lossy().to_string()).collect::<Vec<_>>().join(", "));
    for r in roots {
        let events = Arc::clone(&events);
        std::thread::spawn(move || watch_thread(r, events));
    }
    loop { std::thread::sleep(Duration::from_secs(3600)); }
}

fn cmd_watch(args: &[String]) {
    #[cfg(windows)]
    { watch_impl(args); }
    #[cfg(not(windows))]
    { eprintln!("watch 仅支持 Windows"); std::process::exit(2); }
}

// ------------------------------------------------------------------ main

fn usage() {
    println!("pcl — ProtectCleaner core (Rust): 文件索引 + Everything 式查询\n");
    println!("用法:");
    println!("  pcl index [--root <目录>]... [--threads N]    建立/更新文件索引（默认当前盘用户主目录所在盘）");
    println!("  pcl query \"<表达式>\" [--sort size|name|date|path] [--desc] [--limit N] [--json] [--stats] [--foldersize]");
    println!("  pcl info                                      显示索引统计");
    println!("  pcl serve                                     常驻查询服务（stdin 每行: sort<TAB>desc<TAB>limit<TAB>flags(c/w/r/f)<TAB>query，stdout 返回 JSON 行）");
    println!("  pcl dup [--min <大小>] [--limit N]            查找重复文件（大小 + 首尾 32KB 指纹）");
    println!("  pcl space [--limit N] [--depth D]             目录空间占用 Top（按索引聚合，默认深度 2）");
    println!("  pcl junk [--clean] [--min <大小>]             垃圾清理（按索引匹配临时/缓存/日志/转储，--clean 才删除）");
    println!("  pcl efu <out.efu> [--case --whole --regex] \"<查询>\"  导出 Everything 文件列表（EFU）");
    println!("  pcl http [--port 8765] [--bind 127.0.0.1]     HTTP 查询服务（GET /search 与 /info）");
    println!("  pcl watch [--root <目录>]...                  实时监控目录变化，增量更新索引");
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
        "efu" => cmd_efu(&args[1..]),
        "http" => cmd_http(&args[1..]),
        "watch" => cmd_watch(&args[1..]),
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

fn apply_dupe<'a>(idx: &Index, q: &Query, hits: Vec<&'a Entry>) -> Vec<&'a Entry> {
    if q.dupe_mode == 0 { return hits; }
    let mut counts: std::collections::HashMap<u64, u32> = std::collections::HashMap::new();
    for e in idx.entries.iter().filter(|e| !e.is_dir && e.size > 0) { *counts.entry(e.size).or_insert(0) += 1; }
    hits.into_iter().filter(|e| { let c = counts.get(&e.size).copied().unwrap_or(0); if q.dupe_mode == 1 { c >= 2 } else { c <= 1 } }).collect()
}

// 单趟后序遍历计算所有目录的递归大小（entries 按 rel 升序，逆序遍历即子项先于父项）
fn all_dir_sizes(idx: &Index) -> std::collections::HashMap<String, u64> {
    let mut sizes: std::collections::HashMap<String, u64> = std::collections::HashMap::new();
    for e in idx.entries.iter().rev() {
        let size = if e.is_dir { *sizes.get(&e.rel).unwrap_or(&0) } else { e.size };
        if let Some(pos) = e.rel.rfind(['\\', '/']) {
            let parent = &e.rel[..pos];
            if !parent.is_empty() {
                *sizes.entry(parent.to_string()).or_insert(0) += size;
            }
        }
    }
    sizes
}

fn run_query_json(idx: &Index, _expr: &str, sort: &str, desc: bool, limit: usize, flags: &Query, foldersize: bool) -> String {
    let t0 = Instant::now();
    let dir_sizes = if foldersize { all_dir_sizes(idx) } else { std::collections::HashMap::new() };
    let size_of = |e: &Entry| -> u64 {
        if e.is_dir { if foldersize { dir_sizes.get(&e.rel).copied().unwrap_or(0) } else { 0 } } else { e.size }
    };
    let h0: Vec<&Entry> = idx.entries.iter().filter(|e| entry_matches(e, flags, &idx.root)).collect();
    let mut hits: Vec<&Entry> = apply_dupe(idx, flags, h0);
    match sort {
        "size" => hits.sort_by(|a, b| size_of(a).cmp(&size_of(b)).then_with(|| a.rel.cmp(&b.rel))),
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
    let total_size: u64 = hits.iter().map(|e| size_of(e)).sum();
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
        let sz = if e.is_dir { size_of(e) } else { e.size };
        out.push_str(&format!("{{\"name\":\"{}\",\"path\":\"{}\",\"size\":{},\"mtime\":{},\"isDir\":{}}}",
            json_escape(name), json_escape(&path), sz, e.mtime, e.is_dir));
    }
    out.push_str("]}");
    out
}

fn cmd_serve() {
    use std::io::{BufRead, Write};
    let path = index_path();
    let mut idx = match load_index() {
        Ok(x) => x,
        Err(e) => { eprintln!("未找到索引: {}", e); std::process::exit(1); }
    };
    let mut last_mtime = fs::metadata(&path).and_then(|m| m.modified()).ok();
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
        // 实时监控：索引文件 mtime 变化则自动重载
        if let Ok(md) = fs::metadata(&path) {
            if let Ok(mt) = md.modified() {
                if last_mtime.map_or(true, |l| l != mt) {
                    if let Ok(ix) = load_index() { idx = ix; }
                    last_mtime = Some(mt);
                }
            }
        }
        let parts: Vec<&str> = line.splitn(5, '\t').collect();
        let (sort, desc, limit, parts_flags, expr): (&str, bool, usize, &str, &str) = match parts.len() {
            5 => (parts[0], parts[1] == "1", parts[2].parse::<usize>().unwrap_or(500), parts[3], parts[4]),
            4 => (parts[0], parts[1] == "1", parts[2].parse::<usize>().unwrap_or(500), "", parts[3]),
            1 => ("name", false, 500usize, "", parts[0]),
            _ => ("name", false, 500usize, "", ""),
        };
        let q = parse_query(expr, parts_flags.contains('c'), parts_flags.contains('w'), parts_flags.contains('r'));
        let resp = run_query_json(&idx, expr, sort, desc, limit, &q, parts_flags.contains('f'));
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
    let mut force_case = false;
    let mut force_whole = false;
    let mut regex_all = false;
    let mut foldersize = false;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--sort" | "-s" => { if i + 1 < args.len() { sort = args[i + 1].clone(); i += 2; } else { i += 1; } }
            "--desc" => { desc = true; i += 1; }
            "--limit" | "-n" => { if i + 1 < args.len() { limit = args[i + 1].parse().unwrap_or(0); i += 2; } else { i += 1; } }
            "--json" => { json = true; i += 1; }
            "--stats" => { stats = true; i += 1; }
            "--case" => { force_case = true; i += 1; }
            "--whole" => { force_whole = true; i += 1; }
            "--regex" => { regex_all = true; i += 1; }
            "--foldersize" => { foldersize = true; i += 1; }
            other => { if expr.is_empty() { expr = other.to_string(); } else { expr.push(' '); expr.push_str(other); } i += 1; }
        }
    }
    let idx = match load_index() {
        Ok(x) => x,
        Err(e) => { eprintln!("未找到索引（先运行 pcl index）: {}", e); std::process::exit(1); }
    };
    let t0 = Instant::now();
    let q = parse_query(&expr, force_case, force_whole, regex_all);
    let dir_sizes = if foldersize { all_dir_sizes(&idx) } else { std::collections::HashMap::new() };
    let size_of = |e: &Entry| -> u64 {
        if e.is_dir { if foldersize { dir_sizes.get(&e.rel).copied().unwrap_or(0) } else { 0 } } else { e.size }
    };
    let hits0: Vec<&Entry> = idx.entries.iter().filter(|e| entry_matches(e, &q, &idx.root)).collect();
    let mut hits: Vec<&Entry> = apply_dupe(&idx, &q, hits0);
    match sort.as_str() {
        "size" => hits.sort_by(|a, b| size_of(a).cmp(&size_of(b)).then_with(|| a.rel.cmp(&b.rel))),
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
    let total_size: u64 = hits.iter().map(|e| size_of(e)).sum();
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
                json_escape(&full(&e.rel)), size_of(e), e.mtime, e.is_dir, comma);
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
        let size_s = if e.is_dir { if foldersize { human_size(size_of(e)) } else { "<DIR>".to_string() } } else { human_size(e.size) };
        println!("{:>10}  {:<16}  {:<28}  {}", size_s, format_local_time(e.mtime), name, dir);
    }
    println!("{}", "-".repeat(100));
    println!("匹配 {} 项（共 {}），耗时 {:.2} ms{}", total_matches, human_size(total_size),
        elapsed.as_secs_f64() * 1000.0, if stats { format!("，索引 {} 项", idx.entries.len()) } else { String::new() });
    if limit > 0 && total_matches > hits.len() {
        println!("（仅显示前 {} 项，可用 --limit 调整）", hits.len());
    }
}
