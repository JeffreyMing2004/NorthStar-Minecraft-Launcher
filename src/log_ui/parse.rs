use quick_xml::{Reader, events::Event};
use regex::Regex;
use std::sync::OnceLock;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Level {
    Error,
    Warn,
    Info,
    Debug,
}

impl Level {
    pub const ALL: [Self; 4] = [Self::Error, Self::Warn, Self::Info, Self::Debug];

    pub fn index(self) -> usize {
        self as usize
    }

    pub fn label(self) -> &'static str {
        match self {
            Self::Error => "错误",
            Self::Warn => "警告",
            Self::Info => "信息",
            Self::Debug => "调试",
        }
    }

    fn parse(value: &str) -> Self {
        match value.to_ascii_uppercase().as_str() {
            "ERROR" | "FATAL" | "SEVERE" | "STDERR" => Self::Error,
            "WARN" | "WARNING" => Self::Warn,
            "DEBUG" | "TRACE" | "FINE" | "FINER" | "FINEST" => Self::Debug,
            _ => Self::Info,
        }
    }
}

#[derive(Debug)]
pub(super) struct Entry {
    pub level: Level,
    pub prefix: String,
    pub message: String,
}

impl Entry {
    pub fn text(&self) -> String {
        format!("{}{}", self.prefix, self.message)
    }

    pub fn matches(&self, query: &str, levels: &[bool; 4]) -> bool {
        levels[self.level.index()]
            && (query.is_empty() || self.text().to_lowercase().contains(query))
    }
}

/// Parse complete events independently so a 64 KiB tail can start inside an event,
/// and a live writer's incomplete final event cannot break the rest of the log.
pub(super) fn parse(text: &str) -> Vec<Entry> {
    static START: OnceLock<Regex> = OnceLock::new();
    let start = START.get_or_init(|| Regex::new(r"<(?:log4j:)?Event(?:\s|>)").unwrap());
    static ANSI: OnceLock<Regex> = OnceLock::new();
    let text = ANSI
        .get_or_init(|| Regex::new(r"\x1b\[[0-?]*[ -/]*[@-~]").unwrap())
        .replace_all(text, "");
    let mut result = Vec::new();
    let mut remaining = text.as_ref();
    while let Some(event) = start.find(remaining) {
        plain(&remaining[..event.start()], &mut result);
        remaining = &remaining[event.start()..];
        let end = match event_end(remaining) {
            Ok(Some(end)) => end,
            Ok(None) => return result,
            Err(()) => {
                let next = start
                    .find_at(remaining, 1)
                    .map_or(remaining.len(), |m| m.start());
                plain(&remaining[..next], &mut result);
                remaining = &remaining[next..];
                continue;
            }
        };
        match xml_event(&remaining[..end]) {
            Some(entry) => result.push(entry),
            None => plain(&remaining[..end], &mut result),
        }
        remaining = &remaining[end..];
    }
    plain(remaining, &mut result);
    result
}

fn event_end(text: &str) -> Result<Option<usize>, ()> {
    let mut reader = Reader::from_str(text);
    let mut opened = false;
    loop {
        let event = match reader.read_event() {
            Ok(event) => event,
            Err(quick_xml::Error::Syntax(_)) => return Ok(None),
            Err(_) => return Err(()),
        };
        match event {
            Event::Start(tag) if tag.local_name().as_ref() == b"Event" => {
                if opened {
                    return Err(());
                }
                opened = true;
            }
            Event::End(tag) if tag.local_name().as_ref() == b"Event" => {
                return Ok(Some(reader.buffer_position() as usize));
            }
            Event::Eof => return Ok(None),
            _ => {}
        }
    }
}

fn xml_event(text: &str) -> Option<Entry> {
    let mut reader = Reader::from_str(text);
    let mut level = String::from("INFO");
    let mut thread = String::new();
    let mut logger = String::new();
    let mut timestamp = String::new();
    let mut message = String::new();
    let mut collecting = false;
    loop {
        match reader.read_event().ok()? {
            Event::Start(tag) if tag.local_name().as_ref() == b"Event" => {
                for attribute in tag.attributes() {
                    let attribute = attribute.ok()?;
                    let value = attribute
                        .decoded_and_normalized_value(
                            quick_xml::XmlVersion::Implicit1_0,
                            reader.decoder(),
                        )
                        .ok()?
                        .into_owned();
                    match attribute.key.as_ref() {
                        b"level" => level = value,
                        b"thread" => thread = value,
                        b"logger" => logger = value,
                        b"timestamp" => timestamp = value,
                        _ => {}
                    }
                }
            }
            Event::Start(tag) if matches!(tag.local_name().as_ref(), b"Message" | b"Throwable") => {
                if !message.is_empty() && !message.ends_with('\n') {
                    message.push('\n');
                }
                collecting = true;
            }
            Event::End(tag) if matches!(tag.local_name().as_ref(), b"Message" | b"Throwable") => {
                collecting = false;
            }
            Event::CData(value) if collecting => message.push_str(&value.decode().ok()?),
            Event::Text(value) if collecting => message.push_str(&value.decode().ok()?),
            Event::GeneralRef(value) if collecting => {
                if let Some(character) = value.resolve_char_ref().ok()? {
                    message.push(character);
                } else {
                    message.push_str(quick_xml::escape::resolve_predefined_entity(
                        &value.decode().ok()?,
                    )?);
                }
            }
            Event::Eof => break,
            _ => {}
        }
    }
    let mut prefix = String::new();
    if let Some(time) = timestamp.parse::<u64>().ok().and_then(timestamp_text) {
        prefix.push_str(&format!("[{time}] "));
    }
    if thread.is_empty() {
        prefix.push_str(&format!("[{level}] "));
    } else {
        prefix.push_str(&format!("[{thread}/{level}] "));
    }
    if !logger.is_empty() {
        prefix.push_str(&format!("[{logger}] "));
    }
    Some(Entry {
        level: Level::parse(&level),
        prefix,
        message,
    })
}

fn timestamp_text(milliseconds: u64) -> Option<String> {
    #[cfg(windows)]
    {
        use windows_sys::Win32::{
            Foundation::{FILETIME, SYSTEMTIME},
            System::Time::{FileTimeToSystemTime, SystemTimeToTzSpecificLocalTime},
        };
        let ticks = milliseconds
            .checked_add(11_644_473_600_000)?
            .checked_mul(10_000)?;
        let file = FILETIME {
            dwLowDateTime: ticks as u32,
            dwHighDateTime: (ticks >> 32) as u32,
        };
        let mut utc: SYSTEMTIME = unsafe { std::mem::zeroed() };
        let mut local: SYSTEMTIME = unsafe { std::mem::zeroed() };
        // Both output structures are initialized and only read after API success.
        if unsafe { FileTimeToSystemTime(&file, &mut utc) } != 0
            && unsafe { SystemTimeToTzSpecificLocalTime(std::ptr::null(), &utc, &mut local) } != 0
        {
            return Some(format!(
                "{:02}:{:02}:{:02}",
                local.wHour, local.wMinute, local.wSecond
            ));
        }
        None
    }
    #[cfg(not(windows))]
    {
        let seconds = milliseconds / 1000 % 86400;
        Some(format!(
            "{:02}:{:02}:{:02} UTC",
            seconds / 3600,
            seconds / 60 % 60,
            seconds % 60
        ))
    }
}

fn plain(text: &str, result: &mut Vec<Entry>) {
    static HEADER: OnceLock<Regex> = OnceLock::new();
    static EXCEPTION: OnceLock<Regex> = OnceLock::new();
    let header = HEADER.get_or_init(|| Regex::new(
        r"(?i)^(?:\[[0-9:. -]+\]\s*)?\[(?:[^\]\r\n]*/)?(?P<level>INFO|WARN(?:ING)?|ERROR|FATAL|DEBUG|TRACE|SEVERE|STDERR|STDOUT|CONFIG|FINE(?:R|ST)?)\](?:\s*\[[^\]\r\n]*\])?\s*"
    ).unwrap());
    let exception = EXCEPTION.get_or_init(|| {
        Regex::new(r"^(?:[\w$]+\.)+[\w$]*(?:Exception|Error|Throwable)(?::|$)").unwrap()
    });
    for line in text.lines() {
        // Only remove framing left over from an event cut off by the tail limit.
        let mut line = line;
        for tag in ["Message", "Throwable"] {
            for prefix in ["log4j:", ""] {
                let opening = format!("<{prefix}{tag}><![CDATA[");
                if let Some((_, message)) = line.split_once(&opening) {
                    line = message;
                }
                line = line.trim_end_matches(&format!("]]></{prefix}{tag}>"));
            }
        }
        if line.trim().is_empty()
            || matches!(
                line.trim(),
                "</log4j:Event>"
                    | "</Event>"
                    | "</log4j:Message>"
                    | "</Message>"
                    | "</log4j:Throwable>"
                    | "</Throwable>"
            )
        {
            continue;
        }
        if let Some(capture) = header.captures(line) {
            let end = capture.get(0).unwrap().end();
            result.push(Entry {
                level: Level::parse(&capture["level"]),
                prefix: line[..end].to_owned(),
                message: line[end..].to_owned(),
            });
        } else {
            let trimmed = line.trim_start();
            let continuation = line.starts_with(char::is_whitespace)
                || trimmed.starts_with("Caused by:")
                || trimmed.starts_with("Suppressed:")
                || trimmed.starts_with("... ")
                || exception.is_match(trimmed);
            if continuation && let Some(last) = result.last_mut() {
                last.message.push('\n');
                last.message.push_str(line);
            } else {
                result.push(Entry {
                    level: if exception.is_match(trimmed)
                        || trimmed.starts_with("Exception in thread")
                    {
                        Level::Error
                    } else {
                        Level::Info
                    },
                    prefix: String::new(),
                    message: line.to_owned(),
                });
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn xml_messages_become_readable_records_without_losing_cdata_or_throwables() {
        let entries = parse(
            r#"<log4j:Event logger="net.minecraft.client" timestamp="1796032048338" level="ERROR" thread="Render thread">
<log4j:Message><![CDATA[加载失败 <model> & texture]]></log4j:Message>
<log4j:Throwable><![CDATA[java.lang.RuntimeException: broken
    at test.Client.run(Client.java:42)
Caused by: java.io.IOException: missing]]></log4j:Throwable>
</log4j:Event>"#,
        );
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].level, Level::Error);
        assert!(
            entries[0]
                .prefix
                .contains("[Render thread/ERROR] [net.minecraft.client]")
        );
        assert!(
            entries[0]
                .message
                .starts_with("加载失败 <model> & texture\njava.lang.RuntimeException")
        );
        assert!(entries[0].message.contains("Client.java:42"));
        assert!(!entries[0].text().contains("log4j:"));
        assert_eq!(
            timestamp_text(0).unwrap().len(),
            if cfg!(windows) { 8 } else { 12 }
        );
        assert!(timestamp_text(u64::MAX).is_none() || !cfg!(windows));
    }

    #[test]
    fn partial_tails_and_unfinished_live_records_do_not_expose_xml_framing() {
        let first = "timestamp=\"cut\"><log4j:Message><![CDATA[old message]]></log4j:Message>\n</log4j:Event>\n";
        let event = r#"<log4j:Event level="INFO" thread="main"><log4j:Message><![CDATA[Ready]]></log4j:Message></log4j:Event>"#;
        let incomplete = r#"<log4j:Event level="WARN"><log4j:Message><![CDATA[Wait"#;
        let parsed = parse(&format!("{first}{event}{incomplete}"));
        assert_eq!(parsed.len(), 2);
        assert_eq!(parsed[0].message, "old message");
        assert_eq!(parsed[1].message, "Ready");
        assert!(parse(incomplete).is_empty());
    }

    #[test]
    fn search_and_severity_keep_whole_stacktraces_and_ignore_message_keywords() {
        let entries = parse(
            "[12:01:00] [main/INFO]: No errors or exceptions found\n[12:01:01] [main/ERROR]: Failed\njava.lang.RuntimeException: broken\n\tat test.Client.run(Client.java:42)\nCaused by: java.io.IOException: missing\n[12:01:02] [main/WARN]: Optional mod missing",
        );
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0].level, Level::Info);
        assert_eq!(entries[1].level, Level::Error);
        assert!(entries[1].matches("client.java", &[true, false, false, false]));
        assert!(entries[1].text().contains("Caused by:"));
        assert!(!entries[0].matches("exceptions", &[true, false, false, false]));
        assert_eq!(entries[2].level, Level::Warn);
    }

    #[test]
    fn event_shaped_text_in_cdata_and_ansi_colours_do_not_break_record_boundaries() {
        let entries = parse(
            r#"<Event level="INFO"><Message><![CDATA[Literal <Event> and </Event>]]></Message></Event>"#,
        );
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].message, "Literal <Event> and </Event>");
        let entries = parse("\x1b[33m[WARN] optional\x1b[0m");
        assert_eq!(entries[0].level, Level::Warn);
        assert_eq!(entries[0].text(), "[WARN] optional");
    }

    #[test]
    fn xml_entities_are_decoded_and_malformed_events_remain_accessible() {
        let entries = parse(
            r#"<Event level="WARN" thread="Worker &amp; IO"><Message>a &lt; b &amp; &#x4e2d;</Message></Event>"#,
        );
        assert_eq!(entries[0].message, "a < b & 中");
        assert!(entries[0].prefix.contains("Worker & IO/WARN"));
        let entries = parse(
            "<Event level=broken><Message>keep evidence</Message></Event>\n[INFO] Still running",
        );
        assert!(
            entries
                .iter()
                .any(|entry| entry.message.contains("keep evidence"))
        );
        assert!(
            entries
                .iter()
                .any(|entry| entry.message.contains("Still running"))
        );
    }
}
