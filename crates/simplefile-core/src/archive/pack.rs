//! One cancellable input walk shared by ZIP, TAR and TAR.GZ. Do not
//! silently truncate a growing file or publish an archive missing a source.

use super::engine::{EngineContext, CANCELLED_MESSAGE};
use super::stream::ArchiveMeter;
use std::fs::{self, File, Metadata};
use std::io::{self, Read, Seek, Write};
use std::path::{Path, PathBuf};
use std::time::SystemTime;

struct Source {
    path: PathBuf,
    name: PathBuf,
    size: u64,
    modified: Option<SystemTime>,
    is_dir: bool,
}

impl Source {
    fn changed(&self) -> String {
        format!(
            "{} changed while creating the archive. Try again.",
            self.path.display()
        )
    }

    fn check(&self, metadata: &Metadata) -> Result<(), String> {
        if metadata.file_type().is_symlink()
            || self.is_dir != metadata.is_dir()
            || (!self.is_dir
                && (!metadata.is_file()
                    || self.size != metadata.len()
                    || self.modified != metadata.modified().ok()))
        {
            return Err(self.changed());
        }
        Ok(())
    }

    fn metadata(&self) -> Result<Metadata, String> {
        let meta = fs::symlink_metadata(&self.path)
            .map_err(|e| format!("{}: {e}", self.path.display()))?;
        self.check(&meta)?;
        Ok(meta)
    }

    fn read_into(
        &self,
        meter: &mut ArchiveMeter<'_>,
        write: impl FnOnce(&mut dyn Read, &Metadata) -> Result<(), String>,
    ) -> Result<(), String> {
        self.metadata()?;
        let mut options = fs::OpenOptions::new();
        options.read(true);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            options.share_mode(1); // FILE_SHARE_READ until the entry has finished.
        }
        let file = options
            .open(&self.path)
            .map_err(|e| format!("{}: {e}", self.path.display()))?;
        let metadata = file.metadata().map_err(|e| e.to_string())?;
        self.check(&metadata)?;
        let name = self.name.to_string_lossy();
        let mut reader = ProgressReader {
            input: file.take(self.size),
            meter,
            name: &name,
        };
        write(&mut reader, &metadata)?;
        if reader.input.limit() != 0 {
            return Err(self.changed());
        }
        self.check(
            &reader
                .input
                .get_ref()
                .metadata()
                .map_err(|e| e.to_string())?,
        )?;
        if self.size == 0 {
            reader.meter.advance(0, &name)?;
        }
        Ok(())
    }
}

struct ProgressReader<'m, 'ctx> {
    input: io::Take<File>,
    meter: &'m mut ArchiveMeter<'ctx>,
    name: &'m str,
}

impl Read for ProgressReader<'_, '_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if self.meter.is_cancelled() {
            return Err(io::Error::other(CANCELLED_MESSAGE));
        }
        let n = self.input.read(buf)?;
        if n != 0 {
            self.meter
                .advance(n as u64, self.name)
                .map_err(io::Error::other)?;
        }
        Ok(n)
    }
}

#[derive(Default)]
pub(super) struct PackPlan {
    sources: Vec<Source>,
    total: u64,
}

impl PackPlan {
    /// Public creation validates the collected names without relisting the
    /// tree. Private archive rebuilds must preserve their exact member names.
    pub(super) fn check_local_inputs(&self, ctx: &EngineContext<'_>) -> Result<(), String> {
        for source in &self.sources {
            ctx.check_cancelled()?;
            crate::file_ops::recovery::require_ordinary(&source.path)?;
        }
        Ok(())
    }

    pub(super) fn collect(paths: &[String], ctx: &EngineContext<'_>) -> Result<Self, String> {
        let mut plan = Self::default();
        for path in paths {
            ctx.check_cancelled()?;
            let input = Path::new(path);
            let name = input
                .file_name()
                .ok_or_else(|| format!("Cannot get file name for: {path}"))?;
            plan.walk(input, Path::new(name), ctx)?;
        }
        Ok(plan)
    }

    fn walk(&mut self, root: &Path, prefix: &Path, ctx: &EngineContext<'_>) -> Result<(), String> {
        let mut pending = vec![(root.to_owned(), prefix.to_owned())];
        while let Some((path, name)) = pending.pop() {
            ctx.check_cancelled()?;
            let meta = fs::symlink_metadata(&path).map_err(|error| {
                if error.kind() == io::ErrorKind::NotFound {
                    format!(
                        "{} is no longer there; the archive was not made",
                        path.display()
                    )
                } else {
                    format!(
                        "{} cannot be read ({error}); the archive was not made",
                        path.display()
                    )
                }
            })?;
            if meta.file_type().is_symlink() || !(meta.is_dir() || meta.is_file()) {
                if path == root {
                    return Err(format!(
                        "{} is a link or special entry. Select a regular file or folder.",
                        path.display()
                    ));
                }
                // Nested links are skipped without following a junction or loop.
                continue;
            }
            if meta.is_dir() {
                let mut children = Vec::new();
                for next in fs::read_dir(&path).map_err(|e| format!("{}: {e}", path.display()))? {
                    ctx.check_cancelled()?;
                    children.push(
                        next.map_err(|e| format!("{}: {e}", path.display()))?
                            .file_name(),
                    );
                }
                children.sort_unstable();
                pending.extend(
                    children
                        .into_iter()
                        .rev()
                        .map(|child| (path.join(&child), name.join(child))),
                );
            } else {
                self.total = self
                    .total
                    .checked_add(meta.len())
                    .ok_or("Archive size overflow")?;
            }
            self.sources.push(Source {
                path,
                name,
                size: meta.len(),
                modified: meta.modified().ok(),
                is_dir: meta.is_dir(),
            });
        }
        Ok(())
    }

    pub(super) fn zip(
        &self,
        file: &mut File,
        level: Option<u32>,
        ctx: &EngineContext<'_>,
    ) -> Result<(), String> {
        let mut writer = zip::ZipWriter::new(file);
        let options = zip::write::SimpleFileOptions::default();
        let options = if level == Some(0) {
            options.compression_method(zip::CompressionMethod::Stored)
        } else {
            options
                .compression_method(zip::CompressionMethod::Deflated)
                .compression_level(level.map(|n| n as _))
        };
        self.write_zip(&mut writer, options, ctx)?;
        writer.finish().map_err(|e| e.to_string())?;
        ctx.check_cancelled()
    }

    pub(super) fn add_directory<W: Write + Seek>(
        writer: &mut zip::ZipWriter<W>,
        dir: &Path,
        prefix: &str,
        options: zip::write::SimpleFileOptions,
    ) -> Result<(), String> {
        let ctx = EngineContext::untracked();
        let mut plan = Self::default();
        plan.walk(dir, Path::new(prefix), &ctx)?;
        // The in-place editor already wrote the directory itself.
        plan.sources.remove(0);
        plan.write_zip(writer, options, &ctx)
    }

    fn write_zip<W: Write + Seek>(
        &self,
        writer: &mut zip::ZipWriter<W>,
        options: zip::write::SimpleFileOptions,
        ctx: &EngineContext<'_>,
    ) -> Result<(), String> {
        let mut meter = ArchiveMeter::new(ctx, self.total);
        for source in &self.sources {
            ctx.check_cancelled()?;
            let name = source.name.to_string_lossy().replace('\\', "/");
            if source.is_dir {
                source.metadata()?;
                writer
                    .add_directory(&name, options)
                    .map_err(|e| e.to_string())?;
                meter.advance(0, &name)?;
            } else {
                // Leave room for deflate overhead at the ZIP32 boundary.
                let large = source.size >= u32::MAX as u64 - 16 * 1024 * 1024;
                let options =
                    super::create::with_source_mtime(options.large_file(large), &source.path);
                source.read_into(&mut meter, |reader, _| {
                    writer
                        .start_file(&name, options)
                        .map_err(|e| e.to_string())?;
                    io::copy(reader, writer).map_err(|e| e.to_string())?;
                    Ok(())
                })?;
            }
        }
        ctx.check_cancelled()
    }

    pub(super) fn tar<W: Write>(
        &self,
        file: W,
        gzip: bool,
        level: Option<u32>,
        ctx: &EngineContext<'_>,
    ) -> Result<(), String> {
        if gzip {
            let encoder = flate2::write::GzEncoder::new(
                file,
                level.map(flate2::Compression::new).unwrap_or_default(),
            );
            let encoder = self.write_tar(encoder, ctx)?;
            encoder.finish().map_err(|e| e.to_string())?;
        } else {
            self.write_tar(file, ctx)?;
        }
        ctx.check_cancelled()
    }

    fn write_tar<W: Write>(&self, output: W, ctx: &EngineContext<'_>) -> Result<W, String> {
        let mut writer = tar::Builder::new(output);
        let mut meter = ArchiveMeter::new(ctx, self.total);
        for source in &self.sources {
            ctx.check_cancelled()?;
            if source.is_dir {
                source.metadata()?;
                writer
                    .append_dir(&source.name, &source.path)
                    .map_err(|e| e.to_string())?;
                meter.advance(0, &source.name.to_string_lossy())?;
            } else {
                source.read_into(&mut meter, |reader, meta| {
                    let mut header = tar::Header::new_gnu();
                    header.set_metadata(meta);
                    writer
                        .append_data(&mut header, &source.name, reader)
                        .map_err(|e| e.to_string())
                })?;
            }
        }
        // Surface errors writing the end blocks instead of relying on Drop.
        writer.into_inner().map_err(|e| e.to_string())
    }
}
