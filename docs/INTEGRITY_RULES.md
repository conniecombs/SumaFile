# Integrity rules

What SumaFile must never do to a user's files, and the tests that hold each
rule. A file manager can do everything it was asked to and still lose a file:
these are the things that must hold whatever else changes.

The rules are not new. Each is stated where the behaviour is described, and
each had tests before this list did. The list puts them in one place and
holds them there: `scripts/tests/integrity-rules.test.mjs`, which runs with
CI's repo checks, fails when a test a rule names is renamed, removed or
switched off, until the rule names what holds it now. The tests themselves
run on every push, in CI's Rust and WinUI jobs. The crash tests run three
times over, and once more on a FAT32 and on an exFAT disk.

A rule is written as "## *number*. *rule*", what it protects, and **Held
by:** with a line for each file and the tests in it. Paths starting with
`plugins/remote/` belong to the [pinned plugin workspace](development/README.md#build-the-plugins).
Run `npm run build:plugins -- -Test` for those backend tests.

## 1. A staged file gets its final name after it is complete

The default policy writes each file under a hidden temporary name and gives it its final name
by one rename when it is complete
([How a file is copied](TRANSFER_TUNING.md#how-a-file-is-copied)). Complete
means that every byte was written. What that is proof against depends on
what stops the transfer, and for a copy on the setting "Flush to disk before
finishing each file", which is off by default:

- **SumaFile crashes, is killed or is closed.** A file found under a final
  name is whole, whatever the setting says: Windows holds what was written
  and writes it to the drive. The crash tests stop a transfer before each
  change it makes to the file system, run recovery, and check that every
  file under a destination name is complete, with the setting on and, for
  one small file, with it off.
- **The PC loses power, Windows stops, or a drive is pulled out.** What was
  written and not flushed can be lost. With the setting on, a copy flushes
  each file before the file gets its name, and a file found under a final
  name is whole. A verified copy and a move flush every file whatever the
  setting says. The crash tests check each stop a second time with every
  file cut back to what its last flush put on the drive, which is a model of
  a power loss, not one: for the copies with the setting on, and for the
  moves with it off. That a verified copy with the setting off is flushed is
  held by a count of its flushes, not by that model.
- **With the setting off, a copy that is not verified is not flushed before
  the rename.** After a power loss, a stop of Windows or a pulled drive, a
  file found under a final name may be incomplete: shorter than its source,
  or without bytes that never reached the drive. The source is untouched
  (rule 2), and copying again with "Contents, read in full" finds such a
  file. This is the one promise the default settings do not make, and no
  test claims it: the power-loss model is not run for a copy with the
  setting off.

A per-job direct-write copy explicitly exposes new files while writing. Moves and replacements always use staging or a rename.

Held by:

- `crates/simplefile-service/src/progress/crash.rs` — `one_small_file_copied_into_an_empty_folder`, `a_tree_two_levels_deep`, `two_files_at_once`, `a_file_copied_in_several_streams`, `a_copy_in_checksum_mode`, `one_small_file_copied_without_its_flush`
- `crates/simplefile-service/src/progress/kept.rs` — `a_copy_is_flushed_at_its_end_when_the_setting_is_on_or_it_is_verified`

## 2. A copy never changes its sources

A copy reads its sources and writes nothing to them, also when it fails, is
cancelled or is stopped part-way.

Held by:

- `crates/simplefile-service/src/progress/crash.rs` — `one_small_file_copied_into_an_empty_folder`, `a_copy_that_keeps_both`, `a_hidden_source_file`
- `crates/simplefile-service/src/progress/cloud.rs` — `a_changed_source_a_mismatch_or_a_cancel_cannot_clear_an_ambiguous_rename`
- UI smoke — `transfer-cancellation`

## 3. A move never destroys the only copy of a file

A move deletes a source only after its copy has its final name, was flushed
under that name, and was checked against the source
([Moves](TRANSFER_TUNING.md#moves)). Stopped anywhere, a moved file is
complete in at least one place, and recovery never deletes a partial file
that may be the only copy. A move to another drive flushes each file before
its rename and once more under its final name whatever "Flush to disk before
finishing each file" says: the crash tests of moves run with the setting off,
as the default settings have it, and are checked against the model of a
power loss as well.

Held by:

- `crates/simplefile-service/src/progress/crash.rs` — `files_moved_to_another_volume`, `a_folder_moved_on_the_same_volume`, `a_move_to_another_volume_with_replace`, `a_move_on_the_same_volume_with_replace`, `a_moved_file_that_cannot_be_opened_for_its_last_flush_keeps_its_source`, `a_moved_file_is_flushed_twice_and_a_copied_file_once`
- `crates/sumafile-transfer/src/journal.rs` — `recovery_keeps_an_incomplete_moved_file_whose_source_is_gone`, `recovery_keeps_a_moved_file_when_another_file_has_taken_its_source_name`, `recovery_keeps_a_complete_moved_file_when_its_name_is_taken`
- `crates/simplefile-service/src/progress/parallel.rs` — `a_retried_move_keeps_its_source_when_a_different_file_is_at_the_destination`, `a_retried_move_finishes_a_read_only_destination_with_its_streams`
- `crates/simplefile-service/src/progress/kept.rs` — `a_continued_move_of_a_read_only_file_finishes_and_stays_read_only`
- `crates/simplefile-service/src/progress/safety.rs` — `a_read_only_file_moved_to_another_volume_replaces_its_old_copy_once`
- `crates/simplefile-service/src/progress/rules.rs` — `a_move_keeps_the_source_of_a_file_its_rule_did_not_take`
- `crates/simplefile-service/src/progress/fidelity.rs` — `a_copy_and_move_wait_for_approval_for_an_unsupported_download_mark`
- `crates/sumafile-transfer/src/journal.rs` — `hidden_move_recovery_requires_the_verified_bytes_and_a_free_name`

## 4. A replacement keeps the old file recoverable until the new file is ready

An existing file is not touched until its replacement is complete, and a
Replace that cannot finish puts the old file back
([Conflicts and their answers](TRANSFER_TUNING.md#conflicts-and-their-answers)).
A replacement through the Recycle Bin or a backup rename can temporarily leave the name free. The journal identifies the old file for recovery. A competing file that takes the name is kept. A refusal by an available bin stops the replacement.

Held by:

- `crates/simplefile-service/src/progress/execute.rs` — `unresolved_rules_never_grant_replacement`
- `crates/simplefile-service/src/progress/crash.rs` — `three_files_copied_with_replace`, `three_files_copied_with_replace_through_the_bin`, `a_move_on_the_same_volume_with_replace_through_the_bin`
- `crates/simplefile-service/src/progress/safety.rs` — `a_replace_that_cannot_finish_puts_the_original_back`, `a_refused_recycle_retains_both_originals`, `a_name_taken_meanwhile_leaves_the_original_in_the_bin_and_says_so`, `a_locked_recycle_is_retryable_and_keeps_the_original`
- `crates/sumafile-transfer/src/recycle.rs` — `a_replaced_file_is_not_put_back_over_a_file_that_has_its_name`
- `plugins/remote/backend/src/transfer.rs` — `download_replace_keeps_intervening_edits_swaps_and_removals`, `late_remote_name_conflict_never_discards_somebody_elses_file`, `a_lost_reply_and_wrong_same_size_result_keep_the_original_backup_and_name_it`
- `plugins/remote/backend/tests/replacements.rs` — `replaced_download_is_recoverable_when_enabled_and_respects_opt_out`
- UI smoke — `storage-pressure-recovery`

## 5. Every change to the file system can be stopped before it

The crash tests can only check the stops they can make. So every call in the
transfer engine that creates, writes, renames or deletes has a crash point
before it, and a test reads the engine's source to see that none is without.

Held by:

- `crates/sumafile-transfer/tests/crash_point_coverage.rs` — `every_change_to_the_file_system_has_a_crash_point_before_it`

## 6. Recovery removes and renames only what a record carries the identity of

After an interruption SumaFile cleans up what the transfer left
([Recovery](TRANSFER_TUNING.md#recovery)). It goes by ownership records,
which may themselves be cut short or damaged. A file is removed or put back
only when a record names it and carries its identity on the volume: never a
user's own file, also when a record names one, and never a partial file no
record names. The property test makes 250 folders with records in every
state it can think of, and damages them.

Held by:

- `crates/sumafile-transfer/src/journal.rs` — `recovery_touches_nothing_a_record_does_not_carry_the_identity_of`, `recovery_keeps_a_folder_record_whose_partial_is_now_another_file`, `recovery_keeps_the_backup_of_a_swap_whose_destination_is_now_another_file`

## 7. A comparison changes nothing at either side

"Compare with other pane…" creates, writes, renames and deletes nothing, at
the source or at the destination
([Comparing before copying](TRANSFER_TUNING.md#comparing-before-copying)).

Held by:

- `crates/simplefile-service/src/progress/comparing.rs` — `nothing_is_created_or_written_at_either_side`
- UI smoke — `compare-to-pane`

## 8. A saved scan only ever makes a copy not look

What an earlier copy or a comparison saved can make a later copy leave a
folder unread ([Going on with a copy](TRANSFER_TUNING.md#going-on-with-a-copy)).
It never makes one write, replace or delete. A scan is gone by only where
the copy would do nothing, its file cut short anywhere says only what its
whole lines say, and a folder that is no longer at the destination is read
whatever a scan says of it.

Held by:

- `crates/sumafile-transfer/src/saved_scan.rs` — `what_is_read_back_is_what_the_marks_say`, `a_file_cut_short_anywhere_says_what_its_whole_lines_say`, `a_damaged_file_is_read_without_a_panic`, `a_scan_that_says_it_began_at_no_time_is_not_used`, `the_ledger_tells_whole_and_finished_by_the_rule`, `a_folder_with_nothing_missing_is_finished_for_skip_alone`
- `crates/simplefile-service/src/progress/scans.rs` — `a_scan_made_under_another_answer_is_not_gone_by`, `a_scan_of_a_folder_that_is_gone_is_not_gone_by`, `a_copy_of_what_is_missing_does_not_read_where_nothing_is_missing`

## 9. Cancellation cleans up only safely disposable work

[Cancel](TRANSFER_TUNING.md#cancel) removes unfinished files that belong
to the task when it is safe to do so. Completed files stay. An unconfirmed
rename or a possible last copy requires preserving the evidence. Closing the
application keeps eligible interrupted jobs for manual recovery.

Held by:

- `crates/simplefile-service/src/progress/kept.rs` — `a_cancelled_pass_keeps_nothing`
- `crates/simplefile-service/src/progress/cloud.rs` — `a_changed_source_a_mismatch_or_a_cancel_cannot_clear_an_ambiguous_rename`
- UI smoke — `transfer-cancellation`

## 10. A large file is continued only from the file it was begun from

A file of 64 MiB or more that stops part-way goes on where it stopped
([Large files are continued](TRANSFER_TUNING.md#large-files-are-continued)).
It does so only while its source has the length and the time it had when the
file was begun; otherwise what was kept is deleted and the file is copied
from its first byte. It goes on from its last checkpoint, and a checkpoint
names only bytes that were flushed before its line was written. The file is
also flushed between two checkpoints
([Checkpoints](TRANSFER_TUNING.md#checkpoints)); such a flush writes no line,
so a file whose write or flush fails after one is kept up to the checkpoint
before it. A file that is given up for another reason, such as a source that
can no longer be read, is flushed once more and noted where it stopped.

Held by:

- `crates/simplefile-service/src/progress/kept.rs` — `a_source_that_changed_starts_the_file_again`, `a_file_whose_source_changed_is_deleted`, `a_file_flushed_after_its_last_checkpoint_is_kept_up_to_the_checkpoint`, `a_flush_between_two_checkpoints_leaves_the_block_its_fingerprint`
- `crates/simplefile-service/src/progress/crash.rs` — `a_large_file_with_checkpoints`, `a_large_file_with_checkpoints_and_checksums`, `a_large_file_flushed_between_checkpoints`, `a_flush_between_two_checkpoints_writes_no_line`

## 11. A detected drive swap stops further writes

When the recorded volume changes, the service stops work on that drive
and preserves any move source awaiting deletion. Tracked removable media
must still supply the recorded serial at the safety checks.
[Drive identification and polling limits](TRANSFER_TUNING.md#a-drive-that-drops-out)

Held by:

- `crates/simplefile-service/src/progress/control.rs` — `a_drive_swapped_between_two_files_gets_no_more_files`, `a_file_that_failed_on_a_swapped_drive_is_not_tried_on_the_other`, `destination_swapped_before_retiring_a_move_preserves_the_source`, `resuming_while_the_drive_is_missing_reports_the_wait_again`
- UI smoke — `transfer-drive-wait`

## 12. An archive's entry never lands outside the folder it is extracted into

An entry whose name leads out of the destination (`..`, an absolute path) is
refused, by the built-in ZIP engine and by the sample plugin's. What a
plugin's engine extracted is checked before it is moved into place: a link
among it, which could lead anywhere, stops the extraction.

Held by:

- `crates/simplefile-core/src/archive/tests.rs` — `extract_zip_rejects_parent_traversal`, `engine_full_extract_refuses_links_left_in_staging`
- `crates/hello-plugin-backend/src/main.rs` — `extract_refuses_unsafe_paths`

## 13. What is read from outside is refused when it is damaged, and never obeyed beyond its length

The app reads frames from the file service's pipe and manifests that plugin
authors wrote. Bytes that are not a frame or a manifest are refused as such,
and a frame cannot make the reader ask for more memory than its length
warrants: a few damaged bytes that claim millions of entries are refused
before room is made for them.

Held by:

- `crates/simplefile-ipc/src/frame.rs` — `any_four_bytes_are_a_length_within_the_limit_or_refused`, `a_frame_is_its_payloads_length_and_its_payload`
- `src-winui/SimpleFile.Tests/BoundaryFuzzTests.cs` — `AFrameThatClaimsMoreEntriesThanItHoldsIsRefusedBeforeRoomIsMadeForThem`, `AnyBytesAfterAFramesTagAreDecodedOrRefusedInProportionToTheirLength`, `ADamagedFrameIsDecodedOrRefusedInProportionToItsLength`, `ADamagedManifestIsAManifestOrHasErrors`

## 14. The duplicate checker never takes the last copy of a file, nor a file that changed since the scan

Only a content match allows an action. Name and size matches are for
preview. The checker keeps at least one copy in each group and excludes
protected folders from selection.

The first check can use size and modification time to screen the selection.
After confirmation the service reads the selected files and at least one
retained copy again and compares their hashes with the scan, even for a fresh
scan. It checks the entire group before recycling or permanently deleting
any of its selected files. If the Recycle Bin is unavailable, a second
confirmation triggers another check of just the original selection.
For hard links the service checks each target before replacing it in one
rename. For a move it checks the contents before handing the paths to the
transfer dialog.

The service compares Windows named streams, user extended attributes and
encryption status before recycling, deleting or linking duplicates. The
stream handles remain open against writers. Disk cleanup passes its
SHA-256 group through the same final checks. A unique large file needs
the revision recorded by the scan, including file identity. A replacement
directory cannot reach recursive deletion through this action. Windows
recycling still uses a path checked immediately before the shell call.
Cancelled requests wait for per-item results so Undo can use every
successful Recycle Bin receipt.

Held by:

- `crates/simplefile-core/src/duplicates/tests.rs` — `a_scan_finds_the_copies_a_comparison_of_every_byte_finds`, `hard_links_to_one_file_count_once`, `files_can_be_matched_by_size_and_name_or_by_name_without_reading_them`
- `crates/simplefile-core/src/duplicates/act.rs` — `a_file_that_changed_or_went_since_the_scan_stops_its_group`, `the_copy_that_stays_must_still_be_there_as_it_was`, `final_actions_rehash_both_sides_even_when_metadata_preflight_passed`, `a_cancel_or_missing_keeper_preserves_the_entire_group`, `a_group_with_no_copy_kept_or_matched_by_name_is_never_acted_on`, `a_copy_replaced_by_a_hard_link_is_the_kept_file_under_its_own_name`, `a_copy_that_cannot_be_linked_is_left_as_it_was`
- `crates/simplefile-core/src/duplicates/cache.rs` — `a_damaged_cache_is_read_without_a_panic_and_says_only_what_its_whole_lines_say`
- `src-winui/SimpleFile.Tests/DuplicateCheckerTests.cs` — `OneCopyOfEveryGroupAlwaysStays`, `NothingInAProtectedFolderIsEverSelected`, `GroupsMatchedByNameCanBeLookedAtButNotSelected`, `TheCheckBeforeAnActionNamesWhatStaysWhatGoesAndWhatIsReadAgain`, `PermanentFallbackNeverAddsAnUnconfirmedGroupOrANameDifferingOnlyByCase`, `OnlyAnUnavailableBinForEveryDuplicateAllowsFallbackAndPartialSuccessHasUndo`
- `crates/simplefile-core/src/cleanup.rs` — `a_reviewed_large_file_must_still_be_the_same_file`, `cleanup_uses_the_original_hash_and_keepers_for_removal`
- `crates/simplefile-core/src/duplicates/act.rs` — `differing_streams_block_removal_even_if_the_main_data_is_identical`, `differing_streams_block_link_replacement_even_with_equal_stream_names_and_sizes`, `a_user_attribute_must_also_be_present_on_the_keeper`, `an_active_stream_writer_blocks_both_actions`
- `src-winui/SimpleFile.Tests/UndoRobustnessTests.cs` — `CancelledDuplicateCleanupPreservesTheReceiptAndTheEarlierCopyGuard`, `RecycleFromCleanupWaitsForTheReceiptAndKeepsTheGuardedUndo`
- UI smoke — `duplicate-checker`, `duplicate-streams`, `duplicate-stop`, `cleanup-recheck`

Both recycling commands reject a selection containing an archive member
before changing the first item. The separate `delete_archive_members`
request requires explicit confirmation in the app. The service refuses
physical paths, including the containing archive, before any rewrites.
A failed operation on several files keeps each confirmed receipt. Only
matching receipts for the entire selection can establish that all items
lacked a Recycle Bin.

- `crates/simplefile-core/src/archive/tests.rs` — `recycle_never_rewrites_an_archive_and_mixed_requests_are_refused`
- `src-winui/SimpleFile.Tests/ArchiveRemovalTests.cs` — `ConfirmedMembersUseOneExplicitCommandWithNoTrashUndo`
- `src-winui/SimpleFile.Tests/FileActionResultsTests.cs` — `AShortReplyCannotTriggerPermanentDeletionOfTheWholeSelection`, `ACancelledShellCallStillKeepsTheResultsOfItsCompletedItems`
- UI smoke — `archive-removal`, `file-results`

## 15. A settings file changes only SumaFile's own settings, and can be undone

Only the keys SumaFile itself exports are ever written to a settings file or
taken from one. A plugin's settings, which can hold account details, are not
among them, and neither is what belongs to one session. A file that is not a
settings file, is damaged, or was made by a newer SumaFile is refused whole
and changes nothing. Every value of a file that is read is checked for its
kind. A failed value is skipped and named. The service saves the prior
values and selected changes in one transaction, checking the snapshot
from review. A changed value causes the transaction to fail. Undo leaves
later edits unchecked and keeps a copy of any changes still to restore.
A diagnostic report shows neither a folder the user set nor any
plugin setting, and the user's name is taken out of the log lines it quotes.

Held by:

- `src-winui/SimpleFile.Tests/SettingsArchiveTests.cs` — `NoKeyOfAPluginOrOfTheSessionCanBeExported`, `AKeyThatIsNotASettingOfSumaFileIsNeverAccepted`, `AFileThatIsNotASettingsFileIsRefusedWhole`, `AFileFromANewerVersionIsRefusedAndSaysSo`, `AValueOfTheWrongKindIsSkippedAndNamed`, `AFileThatIsRefusedChangesNothingAndKeepsTheEarlierCopy`, `TheCopyFromBeforeIsWrittenBeforeAnySetting`, `UndoingAnImportPutsBackWhatWasThereAndClearsWhatWasNot`, `AMadeUpSettingsFileIsReadWithoutThrowingAndAcceptsOnlyWhatItShould`
- `src-winui/SimpleFile.Tests/DiagnosticsTests.cs` — `TheReportHoldsNoFolderOfTheUsersAndNoSettingOfAPlugin`, `TheUsersNameAndProfileFolderAreTakenOutOfTheLogs`
- `src-winui/SimpleFile.Tests/SettingsTransactionTests.cs` — `ReviewChangesNothingAndCommitAndUndoEachUseOneBatch`, `ReviewCanKeepALaterEditAndUndoTheRestAcrossRestarts`, `RestoreNeverAcceptsUnreviewedKeysOrAChangedSnapshot`
- UI smoke — `settings-pages`, `settings-review`, `settings-restore`

## 16. Deleting a link never deletes its target

A link (a junction, a symbolic link to a folder or to a file) is removed as a
link, wherever SumaFile removes one: a delete, a temporary link a copy left
behind, the link a Replace moved aside, a link inside a folder being removed,
and a link sent to the Recycle Bin by Undo. The folder or file it points to,
and everything in that folder, stays as it was.

Held by:

- `crates/simplefile-core/src/file_ops.rs` — `deleting_a_folder_junction_removes_the_link_and_keeps_its_folder`
- `crates/simplefile-core/src/archive/tests.rs` — `a_folder_junction_is_removed_as_a_link`, `staging_drop_removes_a_junction_without_touching_its_target`
- `crates/sumafile-transfer/src/staging.rs` — `removing_a_folder_link_removes_the_link_and_keeps_its_folder`
- `crates/simplefile-core/src/file_ops.rs` — `recycling_a_junction_keeps_its_folder_and_files`
- `src-winui/SimpleFile.Tests/UndoCreateLinkTests.cs` — `UndoCreateLinks_RecyclesEachLinkAfterItsIdentityCheck`, `UndoCreateLinks_LeavesANameThatHoldsAnotherItem`

## 17. A sync preserves an unreadable subtree

A missing root stops comparison. An incomplete read protects that path and
its descendants. A previous baseline stays intact for a protected path.
An unexpectedly empty listing requires review. A new failure during
execution stops subsequent deletions.

Held by:

- `src-winui/SimpleFile.Tests/SyncPlanTests.cs` — `AnEmptyOrUnavailableRootCannotSilentlyEraseAPair`, `ProtectedEmptySubtreeCannotCreateDeletions`, `EmptySubfolderOnFirstMirrorNeedsApprovalEvenIfTheRootLooksPopulated`, `SuddenlyEmptySourceCannotAuthorizeDeletesEvenWhenOldItemsWereMatched`, `ChangedSincePreviewIsNotReplacedAndDeletesStopAfterCopyFailure`

## 18. Sync stays inside the two reviewed roots

Validate both paths, each relative name and the chain of parents. Reject
overlapping roots and reparse points in the chain. Recheck the resolved
roots before acting. A selection mirror leaves unrelated siblings alone.

Held by:

- `src-winui/SimpleFile.Tests/SyncPlanTests.cs` — `RejectsOverlappingAndEscapingPaths`, `ExclusionsLinksAndWorkingFilesAreNeverFollowedOrRemoved`, `SelectionMirrorNeverTouchesOtherSiblings`, `ReplacingTheRootAtTheSamePathInvalidatesAReviewedMirror`

## 19. The first two-way comparison never infers a deletion

On the first run, a missing side alone gives no evidence of deletion.
On later runs an edited survivor wins over a deletion. An interrupted
replacement carries its own marker so a gap cannot remove the survivor.

Held by:

- `src-winui/SimpleFile.Tests/SyncPlanTests.cs` — `FirstTwoWayNeverDeletesAndUnchangedPairDoesNoWork`, `EditedFileWinsOverDeletionAndModeChangeResetsHistory`, `RemovedFolderWithAnEditedDescendantRecreatesItsParents`, `RecoveryHasTheExactVersionAfterInterruptionBetweenRetiringAndPublishing`
- `src-winui/SimpleFile.Tests/SyncShutdownTests.cs` — `NextRunAfterAnAbruptProcessExitPreservesBothVersions`

## 20. An old sync decision cannot authorize a changed item

Recheck the metadata on both sides before replacement or removal. A late
conflict between two files can receive a fresh decision. Recheck the
observations again after that prompt. Refuse changes that no longer match.
Equal metadata alone cannot establish byte equality.

Held by:

- `src-winui/SimpleFile.Tests/SyncPlanTests.cs` — `ChangesWhileStagingLeaveTheDestinationAlone`, `AnItemHiddenAfterReviewIsProtected`, `AChangeWhileReviewingALateConflictCannotBeReplaced`, `AOneSidedChangeOrPermanentModeCannotUseALateDecision`, `KeepBothDetectsSameLengthEditToConflictCopyAndPreservesTheTwoOriginals`
- UI smoke — `sync-live-conflict`, `sync-history-restore`, `sync-pause`

## 21. Undo leaves a later replacement or edit alone

A copy that proves ownership supplies a receipt tied to the object it
published. A content match after a lost reply cannot give Undo ownership.
Undo checks identity and revision again. Directories require an identity
check and protection for additions made after the original operation.

Held by:

- `crates/simplefile-service/src/progress/cloud.rs` — `nested_mount_copies_reconcile_lost_replies_but_keep_normal_conflicts_outside_the_rule`
- `src-winui/SimpleFile.Tests/TransferCoordinatorTests.cs` — `BothCopiesAreReportedButUndoOnlyRemovesTheOwnedFile`
- `src-winui/SimpleFile.Tests/UndoRobustnessTests.cs` — `UndoLeavesLaterAdditionsInACreatedFolder`, `UndoLeavesEditedCreatedAndRenamedFiles`, `UndoRefusesAnUnrelatedReplacementEvenAtTheSameSizeAndTime`, `TheServiceRevisionWinsOverAFileSwappedBeforeRegistration`, `RenamingAnEditedFileBackDoesNotAuthorizeUndoOfItsOriginalCopy`
- `src-winui/SimpleFile.Tests/UndoStackTests.cs` — `UndoNeverRemovesAnEmptyReplacementFolder`, `MergeUndoAndRedoPreserveTheExistingTreeAndLaterAdditions`

## 22. A restart never widens an interrupted transfer

Continuing an interrupted operation must preserve every exact destination.
Match a durable job only for the same ordered source and destination pairs.
Discard previous overwrite, in-place and stream-loss permissions. A live
window keeps its exclusive lease until it finishes with the job.

Held by:

- `src-winui/SimpleFile.Tests/TransferQueueStoreTests.cs` — `MatchingCannotBroadenRecoveryOrStartAnUnrelatedQueuedJob`, `QueuedAndPausedTransfersSurviveARestartButLiveJobsAreNotOfferedTwice`, `InterruptedExactTransfersRetainNamesAndDropDestructiveApprovals`, `FailedStagingCannotExposePartOfAJob`
- `src-winui/SimpleFile.Tests/TransferQueueStoreTests.cs` — `DamagedSyncRecordsNeverBecomeRunnableCopiesOnRepeatedRecovery`, `LegacyMovesAndSyncPlansCanBeForgottenWithoutReplayingOrDeletingFiles`
- `crates/simplefile-service/src/progress/cloud.rs` — `a_changed_source_on_lost_reply_neither_blocks_siblings_nor_repeats_review_at_start`, `a_lost_cloud_move_reply_keeps_the_source_and_review_record`
- UI smoke — `restart-queue`

## What is not on this list

An ordinary copy leaves destination-only files alone. Mirror sync has its
own reviewed removal phase. Copying access-control lists remains outside
these rules.

The tests with made-up input (rules 6, 8, 13 and 14) make their inputs from a
case's number, so every run makes the same ones. They are not coverage-guided
fuzzing: they find what a few thousand cut-off, repeated and damaged inputs
find, in a few seconds, on every push. A run of CI started by hand can make
20 or 100 times as many cases
([CI maintenance](development/CI_MAINTENANCE.md#options-of-a-run-started-by-hand)); at
twenty times, the saved scans' test found a first line that made the reader
panic, which the usual 600 cases had not reached.
