use super::params::parse_nullable_params;
use super::params::{
    parse_params, ApplyLabelChangesParams, BatchRenameParams, CompareParams, CopyMoveParams,
    CreateArchiveParams, DiscardKeptFilesParams, DriveListParams, ExternalUrlParams,
    ExtractArchiveParams, GetFileAnnotationsParams, GetFilesWithTagParams, GetLabelPageParams,
    HandshakeParams, NameParams, OpenWithParams, OperationIdParams, PathParams, PathsParams,
    PluginIdParams, PreflightRetryParams, PreflightTransferParams, PreviewParams,
    RegisterArchiveEngineParams, RemoveCleanupFileParams, RenameParams, ResolvedCopyMoveParams,
    SearchFilesParams, SetFileAnnotationsParams, SetTagsForPathParams, SetTagsForPathsParams,
    SettingKeyParams, SettingKeysParams, SettingValueParams, ShortcutParams, SmartFolderIdParams,
    SmartFolderParams, TagCreateParams, TagForPathParams, TagIdParams, TagUpdateParams,
    TransferDrivesParams,
};
use super::{
    async_ops, ArchiveOperation, BlockingJob, BlockingLane, Dispatch, SessionState, APP_VERSION,
};
use serde::Serialize;
use serde_json::{json, Value};
use simplefile_core::utils::dirs_home;
use simplefile_ipc::rpc::{JsonRpcRequest, JsonRpcResponse};
use simplefile_ipc::*;
use std::sync::atomic::Ordering;

// Independent of the client's guard. Announce exactly these ordinary
// methods at login so a host with a different policy refuses this session.
// Facts are scoped to the browser's own launch profile. In particular, an
// inspection that starts a helper process is outside this role.
const EXPLORER_BROWSER_METHODS: &[&str] = &[
    METHOD_GET_APP_VERSION,
    METHOD_LIST_DIRECTORY,
    METHOD_LIST_SUBDIRECTORIES,
    METHOD_GET_ENTRY_INFO,
    METHOD_GET_LISTING_POSITIONS,
    METHOD_GET_LISTING_VIEW_RANGE,
    METHOD_FILE_IDENTITY,
    METHOD_OPEN_LISTING_VIEW,
    METHOD_REFRESH_LISTING_VIEW,
    METHOD_SESSION_CACHE,
    METHOD_WATCH_DIRECTORY,
    METHOD_CLOSE_LISTING_VIEW,
    METHOD_UNWATCH_DIRECTORY,
    METHOD_CANCEL_ENTRY_FACTS,
    METHOD_TRANSFER_DRIVES,
    METHOD_GET_DB_SETTING,
    METHOD_GET_DB_SETTINGS,
    METHOD_GET_FILE_ANNOTATIONS,
    METHOD_GET_TAGS_FOR_PATH,
    METHOD_GET_ENTRY_FACTS,
    METHOD_PUT_ENTRY_FACTS,
];

pub(crate) fn dispatch(state: &mut SessionState, request: &JsonRpcRequest) -> Dispatch {
    if request.jsonrpc != simplefile_ipc::JSONRPC_VERSION {
        return Dispatch::Reply(JsonRpcResponse::error(
            request.id.clone(),
            ERR_INVALID_REQUEST,
            "jsonrpc must be \"2.0\"",
        ));
    }

    if !state.handshake_done && request.method != HANDSHAKE_METHOD {
        return Dispatch::Reply(JsonRpcResponse::error(
            request.id.clone(),
            ERR_INVALID_REQUEST,
            "ipc.handshake must be the first method",
        ));
    }

    if state.explorer_browser
        && !is_control_method(&request.method)
        && !EXPLORER_BROWSER_METHODS.contains(&request.method.as_str())
    {
        return Dispatch::Reply(method_not_found(request));
    }

    // This process owns a disposable single-ticket or shared copy profile.
    // Never give it a second, legacy path to mutate the same destination.
    #[cfg(all(windows, feature = "durable-transfers"))]
    if crate::local_copy::active() && !is_control_method(&request.method) {
        use crate::local_copy::{
            Acknowledge, Lookup, PageRequest, SetAdmission, Submit, WaitRequest,
        };
        return match request.method.as_str() {
            METHOD_GET_LOCAL_COPY_CONFLICT => {
                match parse_params::<crate::local_copy::ConflictRequest>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                        crate::local_copy::inspect_conflict(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_RESOLVE_LOCAL_COPY_CONFLICT => {
                match parse_params::<crate::local_copy::ResolveConflict>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                        crate::local_copy::resolve_conflict(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_GET_LOCAL_COPY_PROGRESS => {
                match parse_params::<crate::local_copy::ProgressRequest>(request) {
                    Ok(params) => reply_result(request, crate::local_copy::progress(params)),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_GET_LOCAL_COPY_PAUSE => {
                match parse_params::<crate::local_copy::ProgressRequest>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                        crate::local_copy::pause_state(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_SET_LOCAL_COPY_PAUSE => {
                match parse_params::<crate::local_copy::SetPause>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::InOrder, move || {
                        crate::local_copy::set_pause(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_GET_LOCAL_COPY_HISTORY => {
                match parse_params::<crate::local_copy::HistoryRequest>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                        crate::local_copy::history_status(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_APPLY_LOCAL_COPY_HISTORY => {
                match parse_params::<crate::local_copy::HistoryCommand>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::InOrder, move || {
                        crate::local_copy::apply_history(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_GET_LOCAL_COPY_REVIEWS => {
                match parse_params::<crate::local_copy::ReviewRequest>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                        crate::local_copy::reviews(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_PRESERVE_LOCAL_COPY_REVIEW => {
                match parse_params::<crate::local_copy::ReviewCommand>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::InOrder, move || {
                        crate::local_copy::preserve(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_CANCEL_LOCAL_COPY => {
                match parse_params::<crate::local_copy::CancelRequest>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::InOrder, move || {
                        crate::local_copy::cancel(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_WAIT_LOCAL_COPY_CHANGE => match parse_params::<WaitRequest>(request) {
                Ok(params) => match crate::local_copy::subscribe(params) {
                    Ok(waiter) => Dispatch::WaitLocalCopy {
                        id: request.id.clone(),
                        waiter,
                    },
                    Err(message) => Dispatch::Reply(JsonRpcResponse::application_error(
                        request.id.clone(),
                        message,
                    )),
                },
                Err(response) => Dispatch::Reply(response),
            },
            METHOD_GET_LOCAL_COPY_PAGE => match parse_params::<PageRequest>(request) {
                Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                    crate::local_copy::page(params)
                }),
                Err(response) => Dispatch::Reply(response),
            },
            METHOD_GET_LOCAL_COPY_ADMISSION => {
                if !request.params.as_ref().is_none_or(Value::is_null) {
                    return Dispatch::Reply(JsonRpcResponse::error(
                        request.id.clone(),
                        ERR_INVALID_PARAMS,
                        "Copy admission status takes no arguments",
                    ));
                }
                reply_blocking(
                    request,
                    BlockingLane::General,
                    crate::local_copy::admission_state,
                )
            }
            METHOD_SET_LOCAL_COPY_ADMISSION => match parse_params::<SetAdmission>(request) {
                Ok(params) => reply_blocking(request, BlockingLane::InOrder, move || {
                    crate::local_copy::set_admission(params)
                }),
                Err(response) => Dispatch::Reply(response),
            },
            METHOD_SUBMIT_LOCAL_FOLDER => {
                match parse_params::<crate::local_copy::SubmitFolder>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::Transfer, move || {
                        crate::local_copy::submit_folder(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_SUBMIT_LOCAL_MOVE => {
                match parse_params::<crate::local_copy::SubmitMove>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::Transfer, move || {
                        crate::local_copy::submit_move(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_SUBMIT_LOCAL_REPLACE => {
                match parse_params::<crate::local_copy::SubmitReplace>(request) {
                    Ok(params) => reply_blocking(request, BlockingLane::Transfer, move || {
                        crate::local_copy::submit_replace(params)
                    }),
                    Err(response) => Dispatch::Reply(response),
                }
            }
            METHOD_SUBMIT_LOCAL_COPY => match parse_params::<Submit>(request) {
                Ok(params) => reply_blocking(request, BlockingLane::Transfer, move || {
                    crate::local_copy::submit(params)
                }),
                Err(response) => Dispatch::Reply(response),
            },
            METHOD_GET_LOCAL_COPY_RECEIPT => match parse_params::<Lookup>(request) {
                Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                    crate::local_copy::lookup(params)
                }),
                Err(response) => Dispatch::Reply(response),
            },
            METHOD_GET_LOCAL_COPY_SNAPSHOT => match parse_params::<Lookup>(request) {
                Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                    crate::local_copy::snapshot(params)
                }),
                Err(response) => Dispatch::Reply(response),
            },
            METHOD_ACKNOWLEDGE_LOCAL_COPY => match parse_params::<Acknowledge>(request) {
                Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                    crate::local_copy::acknowledge(params)
                }),
                Err(response) => Dispatch::Reply(response),
            },
            _ => Dispatch::Reply(method_not_found(request)),
        };
    }

    if !is_control_method(&request.method) && !is_domain_method(&request.method) {
        return Dispatch::Reply(method_not_found(request));
    }

    match request.method.as_str() {
        HANDSHAKE_METHOD if state.handshake_done => Dispatch::Reply(JsonRpcResponse::error(
            request.id.clone(),
            ERR_INVALID_REQUEST,
            "ipc.handshake has already completed for this session",
        )),
        HANDSHAKE_METHOD => {
            let response = handshake(state, request);
            if state.handshake_failures >= MAX_HANDSHAKE_FAILURES {
                // Too many bad tokens: close instead of letting a client guess.
                return Dispatch::Shutdown(response);
            }
            Dispatch::Reply(response)
        }
        HEALTH_METHOD => reply_ok(
            request,
            json!({
                "ok": true,
                "protocolVersion": PROTOCOL_VERSION,
                "appVersion": APP_VERSION,
            }),
        ),
        METHOD_GET_APP_VERSION => reply_ok(request, APP_VERSION),
        METHOD_GET_APP_ABOUT_INFO => {
            reply_ok(request, simplefile_core::updater::get_app_about_info())
        }
        METHOD_CHECK_FOR_UPDATE => reply_blocking(
            request,
            BlockingLane::General,
            simplefile_core::updater::check_for_update,
        ),
        METHOD_INSTALL_CHECKED_UPDATE => async_ops::install_update(request),
        METHOD_GET_HOME_DIR => reply_result(request, dirs_home()),
        METHOD_LIST_DRIVES => match parse_nullable_params::<DriveListParams>(request) {
            Ok(p) if p.mode.as_deref() == Some("light") => reply_blocking(
                request,
                BlockingLane::General,
                simplefile_core::drives::list_drives_light,
            ),
            Ok(p) if p.mode.as_deref() == Some("drive") => match p.path {
                Some(path) => reply_blocking(request, BlockingLane::General, move || {
                    simplefile_core::drives::list_drive(&path)
                }),
                None => Dispatch::Reply(JsonRpcResponse::error(
                    request.id.clone(),
                    ERR_INVALID_PARAMS,
                    "list_drives drive mode requires path",
                )),
            },
            Ok(_) => reply_blocking(
                request,
                BlockingLane::General,
                simplefile_core::drives::list_drives,
            ),
            Err(response) => Dispatch::Reply(response),
        },
        // The settings methods wait on the database, which can wait for
        // another writer. They leave the session loop, which goes on reading
        // cancels and health checks, and run in the order they were sent.
        METHOD_GET_DB_SETTING => match parse_params::<SettingKeyParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::settings_store::get_db_setting(p.key)
            }),
            Err(response) => Dispatch::Reply(response),
        },
        METHOD_GET_DB_SETTINGS => match parse_params::<SettingKeysParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::settings_store::get_db_settings(p.keys)
            }),
            Err(response) => Dispatch::Reply(response),
        },
        METHOD_UPDATE_DB_SETTINGS => {
            match parse_params::<super::params::SettingsBatchParams>(request) {
                Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                    let applied = simplefile_core::settings_store::update_db_settings(
                        &p.expected,
                        &p.changes,
                    )?;
                    if let Some(level) = p
                        .changes
                        .get(crate::logging::LEVEL_SETTING_KEY)
                        .filter(|_| applied)
                    {
                        crate::logging::apply_setting(level.as_deref());
                    }
                    Ok::<bool, String>(applied)
                }),
                Err(response) => Dispatch::Reply(response),
            }
        }
        METHOD_SET_DB_SETTING => match parse_params::<SettingValueParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                // The one setting the service itself acts on when it is written: how much it logs.
                let log_level =
                    (p.key == crate::logging::LEVEL_SETTING_KEY).then(|| p.value.clone());
                simplefile_core::settings_store::set_db_setting(p.key, p.value)?;
                if let Some(level) = log_level {
                    crate::logging::apply_setting(Some(&level));
                }
                Ok::<(), String>(())
            }),
            Err(response) => Dispatch::Reply(response),
        },
        METHOD_SESSION_CACHE => match parse_params::<super::params::SessionCacheParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::InOrder, move || {
                    cache.session_stats(p.budget_bytes, p.clear)
                })
            }
            Err(response) => Dispatch::Reply(response),
        },
        METHOD_LIST_DIRECTORY => async_ops::list_directory(request),
        METHOD_OPEN_LISTING_VIEW => async_ops::open_listing_view(request),
        METHOD_GET_LISTING_POSITIONS => async_ops::get_listing_positions(request),
        METHOD_GET_LISTING_VIEW_RANGE => async_ops::get_listing_view_range(request),
        METHOD_REFRESH_LISTING_VIEW => async_ops::refresh_listing_view(request),
        METHOD_CLOSE_LISTING_VIEW => async_ops::close_listing_view(request),
        METHOD_SELECT_DIRECTORY => Dispatch::Reply(JsonRpcResponse::error(
            request.id.clone(),
            ERR_HOST_OWNED,
            format!("{PREFIX_HOST_OWNED} select_directory"),
        )),
        METHOD_SHOW_MAIN_WINDOW => {
            Dispatch::Reply(JsonRpcResponse::result(request.id.clone(), Value::Null))
        }
        SHUTDOWN_METHOD => {
            Dispatch::Shutdown(JsonRpcResponse::result(request.id.clone(), Value::Null))
        }
        // File operations
        METHOD_CREATE_DIRECTORY => match parse_params::<NameParams>(request) {
            // Off the session loop: inside an archive this can reach an
            // engine that calls back into this connection, and a share that
            // stopped answering would hold every other request.
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let created = simplefile_core::file_ops::create_directory(&p.path, &p.name)?;
                    cache.invalidate_paths([p.path.as_str(), created.as_str()]);
                    Ok::<_, String>(created)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_CREATE_FILE => match parse_params::<NameParams>(request) {
            // Off the session loop: inside an archive this can reach an
            // engine that calls back into this connection, and a share that
            // stopped answering would hold every other request.
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let created = simplefile_core::file_ops::create_file(&p.path, &p.name)?;
                    cache.invalidate_paths([p.path.as_str(), created.as_str()]);
                    Ok::<_, String>(created)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_CREATE_SHORTCUT => match parse_params::<ShortcutParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let parent_path = p.path.clone();
                    let created = simplefile_core::file_ops::create_shortcut(p)?;
                    cache.invalidate_paths([parent_path.as_str(), created.as_str()]);
                    Ok::<_, String>(created)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_CREATE_LINK => match parse_params::<super::params::CreateLinkParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let created = create_link_reply(p)?;
                    let folder = std::path::Path::new(&created.path)
                        .parent()
                        .map(|folder| folder.to_string_lossy().into_owned())
                        .unwrap_or_default();
                    cache.invalidate_paths([folder.as_str(), created.path.as_str()]);
                    Ok::<_, String>(created)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_DELETE_ENTRY => match parse_params::<PathParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    simplefile_core::file_ops::delete_entry(&p.path)?;
                    cache.invalidate_path(&p.path);
                    forget_labels(std::slice::from_ref(&p.path));
                    Ok::<_, String>(Value::Null)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_DELETE_ARCHIVE_MEMBERS => match parse_params::<PathsParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let errors = simplefile_core::archive::delete_archive_entries(&p.paths);
                    // A missing member can be reported after other entries were removed.
                    cache.invalidate_paths(&p.paths);
                    if errors.is_empty() {
                        Ok(())
                    } else {
                        Err(errors.join("; "))
                    }
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_MOVE_TO_TRASH => match parse_params::<PathsParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    // Also when an item failed: the others went all the same,
                    // and a listing kept from before would still show them.
                    let trashed = simplefile_core::file_ops::move_to_trash(&p.paths);
                    cache.invalidate_paths(&p.paths);
                    trashed
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_RESTORE_RECYCLE_BIN => match parse_params::<PathsParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let restored = simplefile_core::recycle_bin::restore_recycle_bin(&p.paths);
                    // Also when an item failed: the ones before it came back.
                    cache.invalidate_paths(&p.paths);
                    if let Ok(restored) = &restored {
                        cache.invalidate_paths(restored);
                    }
                    restored
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_MOVE_TO_TRASH_EACH => match parse_params::<PathsParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let outcomes = simplefile_core::file_ops::move_to_trash_each(&p.paths);
                    cache.invalidate_paths(&p.paths);
                    Ok::<_, String>(outcomes)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_RESTORE_RECYCLE_BIN_EACH => match parse_params::<PathsParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let outcomes = simplefile_core::recycle_bin::restore_recycle_bin_each(&p.paths);
                    cache.invalidate_paths(&p.paths);
                    cache.invalidate_paths(
                        outcomes
                            .iter()
                            .filter_map(|outcome| outcome.result.as_deref()),
                    );
                    Ok::<_, String>(outcomes)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_EMPTY_RECYCLE_BIN => reply_blocking(request, BlockingLane::General, || {
            simplefile_core::recycle_bin::empty_recycle_bin().map(|()| Value::Null)
        }),
        METHOD_RENAME_ENTRY => match parse_params::<RenameParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let renamed = simplefile_core::file_ops::rename_entry(&p.path, &p.new_name)?;
                    cache.invalidate_paths([p.path.as_str(), renamed.as_str()]);
                    carry_labels(&[(p.path.clone(), renamed.clone())]);
                    Ok::<_, String>(renamed)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_BATCH_RENAME => match parse_params::<BatchRenameParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let old_paths: Vec<String> =
                        p.entries.iter().map(|entry| entry.path.clone()).collect();
                    let renamed = simplefile_core::file_ops::batch_rename(p.entries)?;
                    cache.invalidate_paths(&old_paths);
                    cache.invalidate_paths(&renamed);
                    // One new path per entry, in the order they were given.
                    if renamed.len() == old_paths.len() {
                        let pairs: Vec<(String, String)> = old_paths
                            .iter()
                            .cloned()
                            .zip(renamed.iter().cloned())
                            .collect();
                        carry_labels(&pairs);
                    }
                    Ok::<_, String>(renamed)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_COPY_ENTRY => match parse_params::<CopyMoveParams>(request) {
            Ok(p) => transfer_single_blocking(
                request,
                state,
                "copy",
                p.source,
                p.destination,
                "error".to_string(),
            ),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_MOVE_ENTRY => match parse_params::<CopyMoveParams>(request) {
            Ok(p) => transfer_single_blocking(
                request,
                state,
                "move",
                p.source,
                p.destination,
                "error".to_string(),
            ),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_COPY_ENTRY_RESOLVED => match parse_params::<ResolvedCopyMoveParams>(request) {
            Ok(p) => transfer_single_blocking(
                request,
                state,
                "copy",
                p.source,
                p.destination,
                p.conflict_action,
            ),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_MOVE_ENTRY_RESOLVED => match parse_params::<ResolvedCopyMoveParams>(request) {
            Ok(p) => transfer_single_blocking(
                request,
                state,
                "move",
                p.source,
                p.destination,
                p.conflict_action,
            ),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_ENTRY_INFO => match parse_params::<PathParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    if let Some(cached) = cache.get_entry_info(&p.path) {
                        return Ok(cached);
                    }
                    let found = simplefile_core::file_ops::get_entry_info_simple(&p.path)?;
                    cache.put_entry_info(&p.path, found.clone());
                    Ok::<_, String>(found)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_LIST_SUBDIRECTORIES => match parse_params::<PathParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    cache.read_subdirectories(&p.path)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_OPEN_FILE => match parse_params::<PathParams>(request) {
            // An archive entry is materialized through the engine first; a
            // local path can be on a share that stopped answering.
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                crate::shell::open_file(&p.path).map(|()| Value::Null)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_REVEAL_IN_FOLDER => match parse_params::<PathParams>(request) {
            // An archive entry is materialized through the engine first; a
            // local path can be on a share that stopped answering.
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                crate::shell::reveal_in_folder(&p.path).map(|()| Value::Null)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_OPEN_EXTERNAL_URL => match parse_params::<ExternalUrlParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                crate::shell::open_external_url(&p.url).map(|()| Value::Null)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_OPEN_TERMINAL => match parse_params::<PathParams>(request) {
            // The folder is looked at first, which a share that stopped
            // answering would hold.
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                simplefile_core::terminal::open_terminal(p.path).map(|()| Value::Null)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_OPEN_POWERSHELL_ADMIN => match parse_params::<PathParams>(request) {
            // The folder is looked at first, which a share that stopped
            // answering would hold.
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                simplefile_core::terminal::open_powershell_admin(p.path).map(|()| Value::Null)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_LIST_ARCHIVE => match parse_params::<PathParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                simplefile_core::archive::list_archive(p.path)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_ARCHIVE_CAPABILITIES => reply_ok(
            request,
            simplefile_core::archive::get_archive_capabilities(),
        ),
        // Answered here, from the service's own counts: it must not wait on
        // a media process that is starting, busy or hung.
        METHOD_GET_MEDIA_STATUS => reply_ok(request, crate::media_provider::video_status().reply()),
        // Not on the transfer lane: the check of a task that is about to
        // start must not wait for the tasks that run.
        METHOD_PREFLIGHT_RETRY => match parse_params::<PreflightRetryParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                Ok::<_, String>(crate::preflight::retry(&p.files, &p.destination, p.moving))
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_PREFLIGHT_TRANSFER => match parse_params::<PreflightTransferParams>(request) {
            Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                Ok::<_, String>(crate::preflight::check(
                    &params.sources,
                    &params.destination,
                    &params.operation,
                ))
            }),
            Err(response) => Dispatch::Reply(response),
        },
        // It reads folders on drives that may be slow or asleep, so it runs
        // beside the transfers and the session keeps reading.
        METHOD_RECOVER_INTERRUPTED_TRANSFERS => {
            reply_blocking(request, BlockingLane::Transfer, || {
                Ok::<_, String>(crate::interrupted_transfers::at_start())
            })
        }
        // Deleting on a share or a sleeping drive takes its time: beside
        // the transfers, as the clean-up at start.
        METHOD_DISCARD_KEPT_FILES => match parse_params::<DiscardKeptFilesParams>(request) {
            Ok(params) => reply_blocking(request, BlockingLane::Transfer, move || {
                Ok::<_, String>(crate::interrupted_transfers::discard_kept(
                    &params.checkpoints,
                ))
            }),
            Err(response) => Dispatch::Reply(response),
        },
        METHOD_EXTRACT_ARCHIVE => match parse_params::<ExtractArchiveParams>(request) {
            Ok(ExtractArchiveParams {
                archive_path,
                destination,
                operation_id: Some(operation_id),
            }) => Dispatch::ArchiveOperation {
                id: request.id.clone(),
                operation_id,
                operation: ArchiveOperation::Extract {
                    archive_path,
                    destination,
                },
            },
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::Transfer, move || {
                    simplefile_core::archive::extract_archive(
                        p.archive_path,
                        p.destination.clone(),
                    )?;
                    cache.invalidate_path(&p.destination);
                    Ok::<_, String>(Value::Null)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_CREATE_ARCHIVE => match parse_params::<CreateArchiveParams>(request) {
            Ok(CreateArchiveParams {
                paths,
                archive_path,
                format,
                compression,
                operation_id: Some(operation_id),
            }) => Dispatch::ArchiveOperation {
                id: request.id.clone(),
                operation_id,
                operation: ArchiveOperation::Create {
                    paths,
                    archive_path,
                    format,
                    compression,
                },
            },
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::Transfer, move || {
                    simplefile_core::archive::create_archive_with_options(
                        p.paths,
                        p.archive_path.clone(),
                        p.format,
                        p.compression.as_deref(),
                        &simplefile_core::archive::EngineContext::untracked(),
                    )?;
                    cache.invalidate_path(&p.archive_path);
                    Ok::<_, String>(Value::Null)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_REGISTER_ARCHIVE_ENGINE => {
            match parse_params::<RegisterArchiveEngineParams>(request) {
                Ok(p) if !crate::plugin_archive::is_valid_pipe_name(&p.pipe_name) => {
                    Dispatch::Reply(JsonRpcResponse::error(
                        request.id.clone(),
                        ERR_INVALID_PARAMS,
                        "invalid params: pipeName must match [A-Za-z0-9._-]{1,200}",
                    ))
                }
                Ok(p) if !crate::plugin_archive::is_valid_plugin_id(&p.plugin_id) => {
                    Dispatch::Reply(JsonRpcResponse::error(
                        request.id.clone(),
                        ERR_INVALID_PARAMS,
                        "invalid params: pluginId must match ^[a-z0-9][a-z0-9.-]{1,63}$",
                    ))
                }
                Ok(p) => {
                    // Taken here, on the session loop, so tickets follow
                    // the order the host sent its register and unregister
                    // calls, whenever the deferred connect finishes.
                    let ticket = crate::plugin_archive::registration_ticket(&p.plugin_id);
                    reply_blocking(request, BlockingLane::General, move || {
                        let formats = p
                            .formats
                            .into_iter()
                            .map(|format| crate::plugin_archive::PluginArchiveFormat {
                                extension: format.extension,
                                can_list: format.can_list,
                                can_extract: format.can_extract,
                                can_create: format.can_create,
                                can_modify: format.can_modify,
                                engine_name: format.engine_name,
                            })
                            .collect();
                        crate::plugin_archive::register_plugin_engine_with_token(
                            ticket,
                            &p.pipe_name,
                            p.auth_token.as_deref(),
                            formats,
                        )
                        .map(|()| Value::Null)
                    })
                }
                Err(r) => Dispatch::Reply(r),
            }
        }
        METHOD_UNREGISTER_ARCHIVE_ENGINE => match parse_params::<PluginIdParams>(request) {
            Ok(p) => {
                crate::plugin_archive::unregister_plugin_engine(&p.plugin_id);
                reply_ok(request, Value::Null)
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_READ_FILE_PREVIEW => match parse_params::<PreviewParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                simplefile_core::preview::read_file_preview(p.path, p.max_size)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GENERATE_THUMBNAIL => async_ops::generate_thumbnail(request),
        METHOD_GENERATE_THUMBNAILS => async_ops::generate_thumbnails(request),
        METHOD_RENDER_IMAGE_PREVIEW => async_ops::render_image_preview(request),
        METHOD_FILE_IDENTITY => match parse_params::<PathParams>(request) {
            // `None` for a path that is gone or a drive without file IDs: the
            // caller then goes without, as it did before it could ask.
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                Ok::<_, String>(file_identity_token(std::path::Path::new(&p.path)))
            }),
            Err(r) => Dispatch::Reply(r),
        },
        // Never cached: whether a link's target is there changes without the
        // link changing, and so does the number of a file's names.
        METHOD_GET_LINK_INFO => match parse_params::<PathParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                Ok::<_, String>(simplefile_core::links::link_info(std::path::Path::new(
                    &p.path,
                )))
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_COMPUTE_CHECKSUM => match parse_params::<PathParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                simplefile_core::checksum::compute_checksum(p.path)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_IMAGE_METADATA => match parse_params::<PathParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    if let Some(cached) = cache.get_image_metadata(&p.path) {
                        return Ok(cached);
                    }
                    let metadata = simplefile_core::metadata::get_image_metadata(p.path.clone())?;
                    cache.put_image_metadata(&p.path, metadata.clone());
                    Ok::<_, String>(metadata)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_FILE_METADATA => match parse_params::<PathParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    if let Some(cached) = cache.get_file_metadata(&p.path) {
                        return Ok(cached);
                    }
                    let metadata = simplefile_core::metadata::get_file_metadata(p.path.clone())?;
                    cache.put_file_metadata(&p.path, metadata.clone());
                    Ok::<_, String>(metadata)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_OPEN_FILE_WITH => match parse_params::<OpenWithParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                simplefile_core::open_with::open_file_with(p.path, p.application)
                    .map(|()| Value::Null)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_COMPARE_FILES => match parse_params::<CompareParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                simplefile_core::compare::compare_files(p.path_a, p.path_b)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        // Deprecated: use get_folder_metrics for a combined single-traversal query.
        METHOD_CALCULATE_FOLDER_SIZE => async_ops::calculate_folder_size(state, request),
        // Deprecated: use get_folder_metrics for a combined single-traversal query.
        METHOD_COUNT_FOLDER_ITEMS => async_ops::count_folder_items(state, request),
        METHOD_GET_FOLDER_METRICS => async_ops::get_folder_metrics(state, request),
        METHOD_CANCEL_FOLDER_SIZE => async_ops::cancel_folder_size(state, request),
        METHOD_CANCEL_FOLDER_ITEM_COUNT => async_ops::cancel_folder_item_count(state, request),
        METHOD_CANCEL_COUNT_ITEMS => async_ops::cancel_count_items(state, request),
        METHOD_CANCEL_FOLDER_METRICS => async_ops::cancel_folder_metrics(state, request),
        METHOD_GET_ENTRY_FACTS => async_ops::get_entry_facts(state, request),
        METHOD_CANCEL_ENTRY_FACTS => async_ops::cancel_entry_facts(state, request),
        METHOD_PUT_ENTRY_FACTS => async_ops::put_entry_facts(request),
        METHOD_COPY_WITH_PROGRESS => async_ops::copy_with_progress(request),
        METHOD_COMPARE_WITH_PROGRESS => async_ops::compare_with_progress(request),
        METHOD_MOVE_WITH_PROGRESS => async_ops::move_with_progress(request),
        METHOD_CANCEL_OPERATION => async_ops::cancel_operation(request),
        METHOD_REVIEW_TRANSFER_HOLD => {
            match parse_params::<super::params::ReviewTransferHoldParams>(request) {
                Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                    crate::progress::review_transfer_hold(&params.destination, &params.expected)
                }),
                Err(response) => Dispatch::Reply(response),
            }
        }
        // Beside the transfers, not behind them: the task that asks is not
        // queued yet.
        METHOD_TRANSFER_DRIVES => match parse_params::<TransferDrivesParams>(request) {
            Ok(params) => reply_blocking(request, BlockingLane::General, move || {
                let mut paths = params.sources;
                paths.push(params.destination);
                Ok::<_, String>(crate::progress::transfer_drives(&paths))
            }),
            Err(response) => Dispatch::Reply(response),
        },
        // Answered at once: the transfer is told through what its threads
        // share, and stops at their next pause points.
        METHOD_PAUSE_OPERATION => match parse_params::<OperationIdParams>(request) {
            Ok(params) => reply_ok(
                request,
                sumafile_transfer::task::pause(&params.operation_id),
            ),
            Err(response) => Dispatch::Reply(response),
        },
        METHOD_RESUME_OPERATION => match parse_params::<OperationIdParams>(request) {
            Ok(params) => reply_ok(
                request,
                sumafile_transfer::task::resume(&params.operation_id),
            ),
            Err(response) => Dispatch::Reply(response),
        },
        METHOD_SEARCH_FILES => async_ops::search_files(request),
        METHOD_VALIDATE_SEARCH => match parse_params::<SearchFilesParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::General, move || {
                crate::search::validate_search(&p.options)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_CANCEL_SEARCH => async_ops::cancel_search(request),
        METHOD_WATCH_DIRECTORY => async_ops::watch_directory(request),
        METHOD_UNWATCH_DIRECTORY => async_ops::unwatch_directory(request),
        METHOD_DUPLICATE_CHECK => async_ops::duplicate_check(request),
        METHOD_CANCEL_DUPLICATE_CHECK => async_ops::cancel_duplicate_check(request),
        // Before an action on a scan's groups: are the files still as the scan found them.
        METHOD_DUPLICATE_VERIFY => async_ops::duplicate_verify(request),
        METHOD_DUPLICATE_REMOVE => async_ops::duplicate_remove(request),
        METHOD_DUPLICATE_HARD_LINK => async_ops::duplicate_hard_link(request),
        METHOD_DISK_CLEANUP => async_ops::disk_cleanup(request),
        METHOD_REMOVE_CLEANUP_FILE => match parse_params::<RemoveCleanupFileParams>(request) {
            Ok(p) => {
                let cache = state.cache.clone();
                reply_blocking(request, BlockingLane::General, move || {
                    let outcome =
                        simplefile_core::cleanup::remove_reviewed_file(&p.file, p.permanent);
                    cache.invalidate_path(&p.file.path);
                    if p.permanent && outcome.error.is_none() {
                        forget_labels(std::slice::from_ref(&p.file.path));
                    }
                    Ok::<_, String>(outcome)
                })
            }
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_CANCEL_DISK_CLEANUP => async_ops::cancel_disk_cleanup(request),
        // Labels are the database and smart folders a file. They leave the
        // session loop as the settings do: the database's writer is held for
        // a whole batch of cached facts, and while a call waited for it here
        // no cancel and no health check was read. In the order they were
        // sent, so a read sent after a write sees it.
        METHOD_GET_ALL_TAGS => reply_blocking(
            request,
            BlockingLane::InOrder,
            simplefile_core::tags::get_all_tags,
        ),
        METHOD_CREATE_TAG => match parse_params::<TagCreateParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::create_tag(p.name, p.color)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_UPDATE_TAG => match parse_params::<TagUpdateParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::update_tag(p.id, p.name, p.color)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_DELETE_TAG => match parse_params::<TagIdParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::delete_tag(p.id)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_TAGS_FOR_PATH => match parse_params::<TagForPathParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::get_tags_for_path(p.path)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_SET_TAGS_FOR_PATH => match parse_params::<SetTagsForPathParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::set_tags_for_path(p.path, p.tag_ids)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_SET_TAGS_FOR_PATHS => match parse_params::<SetTagsForPathsParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::set_tags_for_paths(p.paths, p.tag_ids, &p.mode)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_APPLY_LABEL_CHANGES => match parse_params::<ApplyLabelChangesParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::apply_label_changes(p.changes)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_LABEL_PAGE => match parse_params::<GetLabelPageParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::label_page(p.after, p.known, p.definitions)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_FILE_ANNOTATIONS => match parse_params::<GetFileAnnotationsParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::annotations::page(p.after, p.known)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_SET_FILE_ANNOTATIONS => match parse_params::<SetFileAnnotationsParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::annotations::apply(p.changes)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_GET_ALL_FILE_TAGS => reply_blocking(
            request,
            BlockingLane::InOrder,
            simplefile_core::tags::get_all_file_tags,
        ),
        METHOD_GET_FILES_WITH_TAG => match parse_params::<GetFilesWithTagParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::tags::get_files_with_tag(p.tag_id)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_LOAD_SMART_FOLDERS => reply_blocking(
            request,
            BlockingLane::InOrder,
            simplefile_core::smart_folders::load_smart_folders,
        ),
        METHOD_SAVE_SMART_FOLDER => match parse_params::<SmartFolderParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::smart_folders::save_smart_folder(p.folder)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        METHOD_DELETE_SMART_FOLDER => match parse_params::<SmartFolderIdParams>(request) {
            Ok(p) => reply_blocking(request, BlockingLane::InOrder, move || {
                simplefile_core::smart_folders::delete_smart_folder(p.id)
            }),
            Err(r) => Dispatch::Reply(r),
        },
        _ => Dispatch::Reply(method_not_found(request)),
    }
}

/// Bad-token attempts tolerated before the session is closed.
const MAX_HANDSHAKE_FAILURES: u8 = 5;

fn method_not_found(request: &JsonRpcRequest) -> JsonRpcResponse {
    JsonRpcResponse::error(
        request.id.clone(),
        ERR_METHOD_NOT_FOUND,
        format!("method not found: {}", request.method),
    )
}

fn reply_ok<T: Serialize>(request: &JsonRpcRequest, result: T) -> Dispatch {
    let value = serde_json::to_value(result).unwrap_or(Value::Null);
    Dispatch::Reply(JsonRpcResponse::result(request.id.clone(), value))
}

fn reply_result<T, E>(request: &JsonRpcRequest, result: Result<T, E>) -> Dispatch
where
    T: Serialize,
    E: ToString,
{
    match result {
        Ok(value) => reply_ok(request, value),
        Err(message) => Dispatch::Reply(JsonRpcResponse::application_error(
            request.id.clone(),
            message.to_string(),
        )),
    }
}

/// Defer a handler body to the blocking scheduler. Anything that touches the
/// disk at scale, the network or a child process goes through here so the
/// session loop keeps reading frames, including cancels, while it runs.
fn reply_blocking<T, E, F>(request: &JsonRpcRequest, lane: BlockingLane, job: F) -> Dispatch
where
    T: Serialize,
    E: ToString,
    F: FnOnce() -> Result<T, E> + Send + 'static,
{
    Dispatch::Blocking {
        id: request.id.clone(),
        job: BlockingJob::new(lane, move || match job() {
            Ok(value) => Ok(serde_json::to_value(value).unwrap_or(Value::Null)),
            Err(error) => Err(error.to_string()),
        }),
    }
}

fn transfer_single_blocking(
    request: &JsonRpcRequest,
    state: &SessionState,
    operation: &'static str,
    source: String,
    destination: String,
    conflict_action: String,
) -> Dispatch {
    let cache = state.cache.clone();
    reply_blocking(request, BlockingLane::Transfer, move || {
        let result = crate::progress::transfer_single_compat(
            operation,
            &source,
            &destination,
            &conflict_action,
        )?;
        cache.invalidate_paths([source.as_str(), destination.as_str(), result.as_str()]);
        if operation == "move" && !result.starts_with("SKIPPED:") {
            carry_labels(&[(source.clone(), result.clone())]);
        }
        Ok::<_, String>(result)
    })
}

/// Labels are stored by path: they follow what a rename or a move moved. A
/// failure here leaves the labels behind and must not fail the operation,
/// which is already done.
pub(crate) fn carry_labels(moves: &[(String, String)]) {
    if let Err(error) = simplefile_core::tags::move_tags(moves) {
        log::warn!(
            "labels, ratings or notes did not follow {} moved item(s): {error}",
            moves.len()
        );
    }
}

/// The labels of what was deleted for good go with it. Items sent to the
/// Recycle Bin keep theirs, so a restored item has its labels again.
pub(crate) fn forget_labels(paths: &[String]) {
    if let Err(error) = simplefile_core::tags::remove_tags_under(paths) {
        log::warn!(
            "labels, ratings or notes of {} deleted item(s) stayed: {error}",
            paths.len()
        );
    }
}

pub(super) fn auth_token_matches(expected: &str, provided: Option<&str>) -> bool {
    let Some(provided) = provided else {
        return false;
    };
    constant_time_eq(expected.as_bytes(), provided.as_bytes())
}

pub(super) fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    let mut diff = left.len() ^ right.len();
    let n = left.len().max(right.len());
    for index in 0..n {
        let a = left.get(index).copied().unwrap_or(0);
        let b = right.get(index).copied().unwrap_or(0);
        diff |= usize::from(a ^ b);
    }
    diff == 0
}

fn handshake(state: &mut SessionState, request: &JsonRpcRequest) -> JsonRpcResponse {
    let params = match parse_params::<HandshakeParams>(request) {
        Ok(params) => params,
        Err(response) => return response,
    };

    if params.protocol_version != PROTOCOL_VERSION {
        return JsonRpcResponse::error(
            request.id.clone(),
            ERR_HANDSHAKE,
            format!(
                "unsupported protocolVersion {}; this service speaks {PROTOCOL_VERSION}",
                params.protocol_version
            ),
        );
    }

    let Some(expected) = state.expected_token.as_deref() else {
        return JsonRpcResponse::error(
            request.id.clone(),
            ERR_INVALID_REQUEST,
            "authToken is required",
        );
    };
    if !auth_token_matches(expected, params.auth_token.as_deref()) {
        state.handshake_failures = state.handshake_failures.saturating_add(1);
        return JsonRpcResponse::error(
            request.id.clone(),
            ERR_INVALID_REQUEST,
            "authToken does not match",
        );
    }

    state.handshake_done = true;
    state
        .binary_hot_frames
        .store(params.binary_hot_frames, Ordering::Relaxed);
    #[cfg(all(windows, feature = "durable-transfers"))]
    let pilot = crate::local_copy::active();
    #[cfg(not(all(windows, feature = "durable-transfers")))]
    let pilot = false;
    let mut result = json!({
        "protocolVersion": PROTOCOL_VERSION,
        "appVersion": APP_VERSION,
        "identifier": APP_IDENTIFIER,
        "methodCount": if pilot { PILOT_DOMAIN_METHOD_COUNT } else { DOMAIN_METHOD_COUNT },
        "binaryHotFrames": params.binary_hot_frames,
        "binaryFrameVersion": simplefile_ipc::BINARY_FRAME_VERSION,
        "transferRequestFrames": !pilot && !state.explorer_browser,
    });
    if state.explorer_browser {
        result["methodCount"] = json!(EXPLORER_BROWSER_METHODS.len());
        result["explorerBrowserMethods"] = json!(EXPLORER_BROWSER_METHODS);
    }
    JsonRpcResponse::result(request.id.clone(), result)
}

/// The identity of what `path` names, as text: the volume and the file's ID
/// on it. The same for as long as the path names the same file or folder.
fn file_identity_token(path: &std::path::Path) -> Option<String> {
    if simplefile_core::archive::is_archive_virtual_path(&path.to_string_lossy()) {
        return None;
    }
    let sumafile_transfer::staging::FileIdentity(volume, file) =
        sumafile_transfer::staging::file_identity(path).ok()?;
    Some(format!("{volume:x}-{file:x}"))
}

/// Makes the link and answers its path and its own identity.
fn create_link_reply(
    p: super::params::CreateLinkParams,
) -> Result<simplefile_core::models::CreatedLink, String> {
    let kind = simplefile_core::links::NewLink::from_wire(&p.kind)
        .ok_or_else(|| format!("Unknown kind of link: {}", p.kind))?;
    let made = simplefile_core::links::create_link(kind, &p.target, &p.link_path)?;
    Ok(simplefile_core::models::CreatedLink {
        identity: file_identity_token(&made),
        path: made.to_string_lossy().into_owned(),
    })
}

#[cfg(test)]
mod file_identity_tests {
    use super::file_identity_token;

    fn scratch(label: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sumafile_create_link_{label}_{}_{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(dir.join("data")).unwrap();
        std::fs::write(dir.join("a.txt"), b"a").unwrap();
        dir
    }

    fn params(
        kind: &str,
        target: &std::path::Path,
        link: &std::path::Path,
    ) -> super::super::params::CreateLinkParams {
        serde_json::from_value(serde_json::json!({
            "kind": kind,
            "target": target.to_string_lossy(),
            "linkPath": link.to_string_lossy(),
        }))
        .unwrap()
    }

    /// A junction's identity is its own, not its folder's: Undo checks it
    /// before the link goes to the Recycle Bin.
    #[cfg(windows)]
    #[test]
    fn create_link_answers_the_path_and_the_links_own_identity() {
        let dir = scratch("junction");
        let link = dir.join("link");
        let made = super::create_link_reply(params("junction", &dir.join("data"), &link)).unwrap();
        let folder_identity = file_identity_token(&dir.join("data"));
        let _ = std::fs::remove_dir(&link);
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(made.path, link.to_string_lossy());
        assert!(made.identity.is_some());
        assert_ne!(made.identity, folder_identity);
    }

    #[test]
    fn create_link_answers_a_conflict_for_a_taken_name() {
        let dir = scratch("taken");
        std::fs::write(dir.join("b.txt"), b"b").unwrap();
        let error =
            super::create_link_reply(params("hard", &dir.join("a.txt"), &dir.join("b.txt")))
                .unwrap_err();
        let unknown =
            super::create_link_reply(params("shortcut", &dir.join("a.txt"), &dir.join("c.txt")))
                .unwrap_err();
        let _ = std::fs::remove_dir_all(&dir);
        assert!(
            error.starts_with(simplefile_ipc::PREFIX_CONFLICT),
            "{error}"
        );
        assert!(unknown.contains("shortcut"), "{unknown}");
    }

    #[test]
    fn a_token_stays_with_the_file_and_changes_when_another_file_takes_its_name() {
        let dir = std::env::temp_dir().join(format!(
            "sumafile_identity_token_{}_{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("notes.txt");
        std::fs::write(&path, b"").unwrap();
        let created = file_identity_token(&path).expect("a file has an identity");
        std::fs::write(&path, b"written to").unwrap();
        assert_eq!(
            file_identity_token(&path).as_ref(),
            Some(&created),
            "the same file, with content"
        );

        // Saved again by replacement: another file under the name.
        let other = dir.join("notes.txt.tmp");
        std::fs::write(&other, b"another").unwrap();
        std::fs::rename(&other, &path).unwrap();
        assert_ne!(file_identity_token(&path), Some(created));

        std::fs::remove_file(&path).unwrap();
        assert_eq!(
            file_identity_token(&path),
            None,
            "a path that is gone has none"
        );
        let _ = std::fs::remove_dir_all(dir);
    }
}
