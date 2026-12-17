//! The commands: stage, unstage, discard, diff, commit, fetch, pull and push.
//!
//! Each resolves the repository of `path` first, so outside a repository it
//! fails with `The current path is not inside a Git repository.` and with no
//! git it fails with [`crate::GIT_NOT_FOUND`]. Every command that changes the
//! repository drops the root's cached status before it runs and again after
//! it finishes, however it finishes.

use std::ffi::OsString;
use std::path::{Path, PathBuf};

use crate::git::Git;
use crate::models::GitCommandResult;
use crate::paths::{existing_path, paths_equal, pathspecs_under_root, repo_relative_path};
use crate::run::{CancelCheck, RunOptions, GIT_LOCAL_TIMEOUT};
use crate::status::{find_root, repo_status, StatusCache};

/// The work tree root that holds `path`.
pub fn repository_root(git: &Git, path: &str) -> Result<PathBuf, String> {
    let path = existing_path(path)?;
    find_root(git, &path, None)?
        .ok_or_else(|| "The current path is not inside a Git repository.".to_string())
}

/// Drops the root's cached status now and again when dropped.
struct Mutation<'a> {
    cache: &'a StatusCache,
    root: &'a Path,
}

impl<'a> Mutation<'a> {
    fn begin(cache: &'a StatusCache, root: &'a Path) -> Mutation<'a> {
        cache.forget(root);
        Mutation { cache, root }
    }
}

impl Drop for Mutation<'_> {
    fn drop(&mut self) {
        self.cache.forget(self.root);
    }
}

fn os_args(args: &[&str]) -> Vec<OsString> {
    args.iter().map(OsString::from).collect()
}

fn run_path_command(
    git: &Git,
    root: &Path,
    command_name: &str,
    prefix_args: &[&str],
    pathspecs: &[String],
    summary: &str,
) -> Result<GitCommandResult, String> {
    let mut args = os_args(prefix_args);
    args.extend(pathspecs.iter().map(OsString::from));
    git.run_in_root(root, &args, true, &RunOptions::local(command_name), summary)
}

pub fn stage(
    git: &Git,
    cache: &StatusCache,
    path: &str,
    paths: &[String],
) -> Result<GitCommandResult, String> {
    let root = repository_root(git, path)?;
    let pathspecs = pathspecs_under_root(&root, paths)?;
    let _mutation = Mutation::begin(cache, &root);
    run_path_command(
        git,
        &root,
        "stage",
        &["add", "--"],
        &pathspecs,
        "Staged selected Git path(s).",
    )
}

pub fn unstage(
    git: &Git,
    cache: &StatusCache,
    path: &str,
    paths: &[String],
) -> Result<GitCommandResult, String> {
    let root = repository_root(git, path)?;
    let mut pathspecs = pathspecs_under_root(&root, paths)?;
    let _mutation = Mutation::begin(cache, &root);
    // A staged rename is two entries of the index: the new name, added, and
    // the old name, deleted. The selection names the new one; the old one
    // goes with it, or it stays staged for deletion and the next commit
    // deletes the file from the repository. A status that cannot be read
    // leaves the selection as it is: git then unstages what it was given.
    if let Ok(status) = repo_status(git, cache, &root) {
        let originals: Vec<String> = status
            .changes
            .iter()
            .filter(|change| change.index_status == "R")
            .filter(|change| {
                pathspecs
                    .iter()
                    .any(|pathspec| path_is_within(&change.path, pathspec))
            })
            .filter_map(|change| change.original_path.clone())
            .collect();
        for original in originals {
            push_unique_pathspec(&mut pathspecs, original);
        }
    }
    run_path_command(
        git,
        &root,
        "unstage",
        unstage_args(git, &root),
        &pathspecs,
        "Unstaged selected Git path(s).",
    )
}

/// How the index entries of some paths are taken back. With a commit to
/// restore from, `git restore --staged`. Before the first commit there is no
/// HEAD ("could not resolve HEAD"): the entries are removed from the index,
/// and the files stay.
fn unstage_args(git: &Git, root: &Path) -> &'static [&'static str] {
    if git
        .query(root, &["rev-parse", "--verify", "--quiet", "HEAD"])
        .is_ok()
    {
        &["restore", "--staged", "--"]
    } else {
        // `-f`: an entry that differs from its file (added, then edited
        // again) is taken away as well. With `--cached` only the index
        // changes; the file is never touched.
        &["rm", "--cached", "-r", "-f", "--quiet", "--"]
    }
}

fn path_is_within(pathspec: &str, prefix: &str) -> bool {
    if paths_equal(pathspec, prefix) {
        return true;
    }
    let clean_prefix = prefix.replace('\\', "/");
    let clean_prefix = clean_prefix.trim_end_matches('/');
    if clean_prefix.is_empty() {
        return false;
    }
    let clean_path = pathspec.replace('\\', "/");
    clean_path
        .get(..clean_prefix.len())
        .is_some_and(|head| head.eq_ignore_ascii_case(clean_prefix))
        && clean_path[clean_prefix.len()..].starts_with('/')
}

fn push_unique_pathspec(list: &mut Vec<String>, pathspec: String) {
    if !list.iter().any(|existing| paths_equal(existing, &pathspec)) {
        list.push(pathspec);
    }
}

/// Restores tracked paths from the index and HEAD, and deletes the selected
/// untracked paths (and newly added ones) with `git clean -fd`. Nothing that
/// was not selected changes.
pub fn discard(
    git: &Git,
    cache: &StatusCache,
    path: &str,
    paths: &[String],
) -> Result<GitCommandResult, String> {
    let root = repository_root(git, path)?;
    let pathspecs = pathspecs_under_root(&root, paths)?;
    let _mutation = Mutation::begin(cache, &root);
    let status = repo_status(git, cache, &root)?;
    let change_of = |pathspec: &str| {
        status
            .changes
            .iter()
            .find(|change| change.path == pathspec)
            .or_else(|| {
                status
                    .changes
                    .iter()
                    .find(|change| paths_equal(&change.path, pathspec))
            })
    };
    let is_untracked_path = |pathspec: &str| {
        status
            .changes
            .iter()
            .any(|change| change.untracked && path_is_within(pathspec, &change.path))
    };
    let mut staged_restore = Vec::new();
    let mut worktree_restore = Vec::new();
    let mut cleanable = Vec::new();
    let mut renamed = Vec::new();

    for pathspec in &pathspecs {
        // A case-sensitive worktree can contain both the renamed file and
        // an untracked original with only the case of the name changed.
        let change = change_of(pathspec);
        if change.is_none_or(|entry| entry.untracked) && is_untracked_path(pathspec) {
            push_unique_pathspec(&mut cleanable, pathspec.clone());
            continue;
        }

        push_unique_pathspec(&mut staged_restore, pathspec.clone());
        match change {
            // A conflict (a file both sides added shows "A" too) is not a new
            // file: the working tree gets back what this branch has.
            Some(change) if change.conflicted => {
                push_unique_pathspec(&mut worktree_restore, pathspec.clone());
            }
            Some(change) if change.index_status == "A" || change.index_status == "C" => {
                push_unique_pathspec(&mut cleanable, pathspec.clone());
            }
            Some(change) if change.index_status == "R" => {
                let orig = change
                    .original_path
                    .as_ref()
                    .ok_or("The rename has no original path")?;
                let old = root.join(orig);
                // A staged rename can have a second, untracked file at the
                // old name. Check the whole selection before changing the index.
                let alias = match std::fs::symlink_metadata(&old) {
                    Err(e) if e.kind() == std::io::ErrorKind::NotFound => false,
                    Ok(meta) if paths_equal(pathspec, orig) && meta.is_file()
                        && std::fs::canonicalize(&old).is_ok_and(|actual|
                            std::fs::canonicalize(root.join(pathspec)).is_ok_and(|new| new == actual)) => true,
                    _ => return Err(format!("Cannot discard rename {orig} -> {pathspec}: the original path is occupied or inaccessible. Move it aside first.")),
                };
                // The index is case-sensitive even when the worktree is not.
                if !staged_restore.contains(orig) {
                    staged_restore.push(orig.clone());
                }
                if alias {
                    push_unique_pathspec(&mut worktree_restore, orig.clone());
                } else {
                    renamed.push(orig.clone());
                    push_unique_pathspec(&mut cleanable, pathspec.clone());
                }
            }
            _ => {
                push_unique_pathspec(&mut worktree_restore, pathspec.clone());
            }
        }
    }

    let mut results = Vec::new();
    if !staged_restore.is_empty() {
        results.push(run_path_command(
            git,
            &root,
            "discard",
            unstage_args(git, &root),
            &staged_restore,
            "Unstaged selected Git path(s).",
        )?);
    }

    if !renamed.is_empty() {
        // Without --force checkout-index refuses a file that appeared
        // after preflight. Do not clean the selected new names on failure.
        results.push(run_path_command(
            git,
            &root,
            "discard",
            &["checkout-index", "--"],
            &renamed,
            "Restored original Git name(s).",
        )?);
    }
    if !worktree_restore.is_empty() {
        results.push(run_path_command(
            git,
            &root,
            "discard",
            &["restore", "--worktree", "--"],
            &worktree_restore,
            "Discarded selected Git working tree change(s).",
        )?);
    }

    if !cleanable.is_empty() {
        results.push(run_path_command(
            git,
            &root,
            "discard",
            &["clean", "-fd", "--"],
            &cleanable,
            "Removed selected untracked Git path(s).",
        )?);
    }

    Ok(combine_results(
        "git discard",
        "Discarded selected Git path(s).",
        results,
    ))
}

/// The staged and the working tree diff of one path, each under its own
/// heading. Like status it runs no program the repository configures: the
/// filter drivers are switched off (see [`Git::filter_overrides`]), and
/// `--no-ext-diff --no-textconv` skip `diff.external` and every diff
/// driver's `command` and `textconv`. `--ignore-submodules=dirty
/// --submodule=short` keep git from starting a `git status` or a `git diff`
/// inside a submodule.
pub fn diff(git: &Git, cache: &StatusCache, path: &str, file_path: &str) -> Result<String, String> {
    let root = repository_root(git, path)?;
    let pathspec = repo_relative_path(&root, file_path)?;
    let status = repo_status(git, cache, &root)?;
    if status
        .changes
        .iter()
        .any(|change| change.untracked && path_is_within(&pathspec, &change.path))
    {
        return Ok(
            "No Git diff is available for untracked files until they are staged.".to_string(),
        );
    }

    let config = git.filter_overrides(&root, None)?;
    let diff_of = |cached: &[&str]| {
        let mut args = vec![
            "diff",
            "--no-ext-diff",
            "--no-textconv",
            "--ignore-submodules=dirty",
            "--submodule=short",
        ];
        args.extend_from_slice(cached);
        args.extend(["--", pathspec.as_str()]);
        git.query_with(&root, &config, &args, None)
    };
    let staged = diff_of(&["--cached"])?;
    let working = diff_of(&[])?;

    let mut sections = Vec::new();
    if !staged.trim().is_empty() {
        sections.push(format!("Staged changes\n\n{staged}"));
    }
    if !working.trim().is_empty() {
        sections.push(format!("Working tree changes\n\n{working}"));
    }

    Ok(if sections.is_empty() {
        "No Git diff for the selected path.".to_string()
    } else {
        sections.join("\n\n")
    })
}

/// Commits the staged changes with the trimmed `message`; hooks run.
pub fn commit(
    git: &Git,
    cache: &StatusCache,
    path: &str,
    message: &str,
    cancel: Option<CancelCheck>,
) -> Result<GitCommandResult, String> {
    let root = repository_root(git, path)?;
    let message = message.trim();
    if message.is_empty() {
        return Err("Commit message is required.".to_string());
    }

    let _mutation = Mutation::begin(cache, &root);
    git.run_in_root(
        &root,
        &[
            OsString::from("commit"),
            OsString::from("-m"),
            OsString::from(message),
        ],
        false,
        &RunOptions {
            name: "commit".to_string(),
            timeout: GIT_LOCAL_TIMEOUT,
            cancel,
        },
        "Commit completed.",
    )
}

/// fetch, pull or push.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RemoteCommand {
    Fetch,
    Pull,
    Push,
}

impl RemoteCommand {
    pub fn subcommand(self) -> &'static str {
        match self {
            RemoteCommand::Fetch => "fetch",
            RemoteCommand::Pull => "pull",
            RemoteCommand::Push => "push",
        }
    }

    fn args(self) -> &'static [&'static str] {
        match self {
            RemoteCommand::Fetch => &["--prune"],
            RemoteCommand::Pull | RemoteCommand::Push => &[],
        }
    }

    /// The Transfers row's verb: `Fetching`, `Pulling` or `Pushing`.
    pub fn progress_verb(self) -> &'static str {
        match self {
            RemoteCommand::Fetch => "Fetching",
            RemoteCommand::Pull => "Pulling",
            RemoteCommand::Push => "Pushing",
        }
    }
}

/// Runs `command` in the repository whose root is `root`.
pub fn remote_in_root(
    git: &Git,
    cache: &StatusCache,
    root: &Path,
    command: RemoteCommand,
    cancel: Option<CancelCheck>,
) -> Result<GitCommandResult, String> {
    let _mutation = Mutation::begin(cache, root);
    git.run_remote(root, command.subcommand(), command.args(), cancel)
}

pub fn fetch(
    git: &Git,
    cache: &StatusCache,
    path: &str,
    cancel: Option<CancelCheck>,
) -> Result<GitCommandResult, String> {
    let root = repository_root(git, path)?;
    remote_in_root(git, cache, &root, RemoteCommand::Fetch, cancel)
}

pub fn pull(
    git: &Git,
    cache: &StatusCache,
    path: &str,
    cancel: Option<CancelCheck>,
) -> Result<GitCommandResult, String> {
    let root = repository_root(git, path)?;
    remote_in_root(git, cache, &root, RemoteCommand::Pull, cancel)
}

pub fn push(
    git: &Git,
    cache: &StatusCache,
    path: &str,
    cancel: Option<CancelCheck>,
) -> Result<GitCommandResult, String> {
    let root = repository_root(git, path)?;
    remote_in_root(git, cache, &root, RemoteCommand::Push, cancel)
}

fn combine_results(
    command: &str,
    summary: &str,
    results: Vec<GitCommandResult>,
) -> GitCommandResult {
    GitCommandResult {
        command: command.to_string(),
        exit_code: results.last().map(|result| result.exit_code).unwrap_or(0),
        stdout: results
            .iter()
            .map(|result| result.stdout.trim())
            .filter(|value| !value.is_empty())
            .collect::<Vec<_>>()
            .join("\n"),
        stderr: results
            .iter()
            .map(|result| result.stderr.trim())
            .filter(|value| !value.is_empty())
            .collect::<Vec<_>>()
            .join("\n"),
        summary: summary.to_string(),
    }
}
