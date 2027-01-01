# Minimum distinct xUnit rows needed for a local comparison. Keep this
# contract independent of test discovery, which can lose a whole test class.
function Get-PilotScenarioRequirements($Modes) {
    $required = [ordered]@{
        CheckedSetup = @{
            'UpdateInstallGuardTests.OfferKeepsTheExactCheckedValuesAcrossConfirmation' = 2
            'UpdateInstallGuardTests.InstallationProofTravelsFromTheResultToTheCheckedCommand' = 1
            'UpdateInstallGuardTests.IncompleteOrNonInstallableReleasesOnlyOfferTheDownloadPage' = 1
            'UpdateInstallGuardTests.OnlyKnownIdleCountsPermitAnUpdate' = 1
            'UpdateInstallGuardTests.BlockCountsRunningAndWaitingTransfers' = 5
            'UpdateInstallGuardTests.RechecksAfterSavingAndDownloadingBeforeVoluntaryShutdown' = 1
            'UpdateInstallGuardTests.FailedSaveStopsTheUpdateBeforeLaunch' = 1
            'UpdateInstallGuardTests.OnlyTheExactSettingsOperationMayBeExcludedFromTheHandoff' = 1
            'UpdateInstallGuardTests.BackgroundSwitchRequiresCurrentWorkspaceAndIdleCountsThroughClose' = 1
            'UpdateInstallGuardTests.TransferReadinessIsRequiredBeforeSavingAndClosingAndMayChangeDuringInspection' = 1
            'UpdateSettingsCheckpointTests.ReadsClosedAndUncheckpointedWorkspacesWithoutCreatingOrModifyingSidecars' = 1
            'UpdateSettingsCheckpointTests.NewDesktopCannotAcceptAmbiguousSettingsOrUseStartupDefaults' = 5
            'UpdateSettingsCheckpointTests.MissingDatabaseAndPendingJournalNeverCreateOrRepairAProfile' = 1
            'UpdateActivationTests.RejectsMalformedOrMissingChallenge' = 7
            'UpdateActivationTests.AlternateLaunchConsumesChallengeWithoutResponding' = 5
            'UpdateActivationTests.DamagedCheckpointCannotBecomeAPortableLaunch' = 3
            'UpdateActivationTests.InvalidCheckedLaunchCannotFallBackToAnotherWriter' = 1
            'UpdateActivationTests.StartupRefusesStaleConsentAndPreservesTheLatestUserWrites' = 1
            'UpdateActivationTests.FirstResultWinsEvenIfStartupAndCloseOverlap' = 4
            'UpdateActivationTests.SetupCanExitBeforeTheDesktopIsReady' = 1
        }
        Publisher = @{
            ManagedTransactionPublisherRejectsInFlightOldFeed = 2
            ManagedTransactionPublisherCannotClearHoldOrRescue = 2
            ManagedTransactionPublisherRechecksBeforeConfirming = 2
            ManagedTransactionPublisherRejectsInvalidTransition = 11
            ManagedTransactionPublisherReconcilesInterruptionAndBlocksRetiredKeys = 2
            ManagedTransactionPublisherRequiresNewerOfferAndFreshConsent = 2
            ManagedTransactionPublisherRequiresReattestedRollback = 1
        }
        Journey = @{
            ManagedTransactionJourneySignedPreparationSurvivesLostCopyAndConflictClient = 1
            ManagedTransactionJourneyProtectsUnfinishedWorkUndoAndWorkspaceAcrossFailedTrial = 1
            ManagedTransactionJourneyRestoresPinnedPanesAndFencesDesktopCommands = 1
            ManagedTransactionJourneyRequiresAReadableWorkspaceBeforeTrial = 7
            ManagedTransactionJourneyProtectsReadableWorkspaceCopies = 3
            ManagedTransactionJourneyReturnsToOldCodeWithNewData = 2
            ManagedTransactionJourneyFencesSettingsAndWorkspaceBackup = 13
            CheckedUpdateOfferRefusesDriftOverTheOrdinaryPipe = 2
            CheckedUpdateOfferBindsTheSavedProfileOverTheOrdinaryPipe = 3
            ManagedTransactionJourneyLeavesLegacyCommandsUnchanged = 1
            ManagedTransactionJourneyKeepsPausedCopyBeyondRecentHistory = 1
            ManagedTransactionFolderRequiresTheCandidateReaderBeforeTrial = 1
            ManagedTransactionFolderPreservesIdentitiesAcrossHandoff = 4
            ManagedTransactionFolderLegacyV4KeepsVerifiedMovesWithoutEnablingCreation = 1
            ManagedTransactionFolderRejectsUnsettledOrProductionOnlyLayouts = 2
            ManagedTransactionJourneyUncertainPublicationBlocksRivalWriterAndMaintenance = 1
            ManagedTransactionJourneyJ5RepairsBaseBeforeRecoveringActivation = 6
        }
        Settings = @{
            ManagedTransactionReadsAcrossPublicationButRefusesAHeldJournal = 2
            ManagedTransactionDoesNotReinitializeADamagedJournal = 1
            ManagedTransactionEnrollmentPreservesAnOrphanedJournal = 1
            ManagedTransactionRefusesToReplaceAChangedSelection = 6
            ManagedTransactionRecoveryStopsIfTheRollbackSelectionIsReplaced = 1
            ManagedTransactionPreservesUnexpectedSelectionStreams = 1
            ManagedTransactionPublicationPreservesLateArrivals = 2
            ManagedTransactionSettingsBindsApprovalAndRejectsStaleOrDamagedRequests = 1
            ManagedTransactionSettingsRecoversOnlyTheObservedWorker = 3
            ManagedTransactionSettingsReattachesToOnlyTheCapturedPause = 1
            ManagedTransactionSettingsPreparesSignedBundlesBeforeRequestingApproval = 4
            ManagedTransactionSettingsChecksFreshHeadAndNeverInstallsAnUnverifiedStage = 3
            ManagedTransactionSettingsRejectsUnownedOrStalePreparation = 3
        }
        Feed = @{
            ManagedTransactionFeedMeasuresEachDirectUpdateAgainstItsOwnFullDownload = 1
            ManagedTransactionFeedDeliversDirectlyFromOnlyTheSelectedBaseline = 7
            ManagedTransactionFeedAuthenticatesBeforeFetchingAnyObject = 5
            ManagedTransactionFeedFailedDownloadPreservesSelectionAndCanRetry = 5
            ManagedTransactionFeedFullFallbackCannotAuthorizeABrokenPredecessor = 4
            ManagedTransactionFeedAllowsHandoffDuringFetchAndRefusesStalePublication = 1
            ManagedTransactionFeedHonorsAHoldThatArrivesAfterConcurrentStaging = 1
            ManagedTransactionFeedRechecksBytesEvenOnACacheHit = 1
            ManagedTransactionFeedRechecksConsentBeforeClosingAdmission = 4
            ManagedTransactionFeedRejectsAHoldEvenWhenAllSelectedBytesAreLocal = 1
            ManagedTransactionFeedRejectsInvalidDirectPolicyBeforeRecordingOrFetching = 6
            ManagedTransactionFeedRejectsOlderMetadataAfterAFailedDownload = 1
            ManagedTransactionFeedRemembersAChangedOfferWithoutTheRequestedComponent = 2
            ManagedTransactionFeedStagesBeforeSeparateConsentAndHonorsTheCommittedFloor = 3
        }
        Delta = @{
            ManagedTransactionLoadRoundsRequireCompleteRotations = 7
            ManagedTransactionDeltaLoadPairRequiresBothRevisionsAndOriginalBytes = 1
            ManagedTransactionDeltaMeasuresOneSignedPair = 2
            ManagedTransactionDeltaFeedMatchesFull = 4
            ManagedTransactionDeltaFeedRequiresExplicitBaseAndSelectedComponent = 3
            ManagedTransactionDeltaFeedRetriesOnlyDamagedBodies = 3
            ManagedTransactionDeltaFeedRejectsInvalidOrWithdrawnOffers = 5
            ManagedTransactionDeltaFeedRequiresFreshConsent = 2
            ManagedTransactionDeltaFallbackIsBounded = 9
            ManagedTransactionDeltaFallsBackFromSignedMalformedFrames = 5
            ManagedTransactionDeltaChecksSegmentBoundariesAndFallback = 9
            ManagedTransactionDeltaWorkerRoundTripsAtPipeLimits = 2
            ManagedTransactionDeltaNoChangesNeedNoPayload = 2
            ManagedTransactionDeltaPackagerRejectsUnpublishableInput = 4
            ManagedTransactionDeltaReattachesLatestReceiptAfterSelection = 2
            ManagedTransactionDeltaRejectsInvalidOffersWithoutPublication = 7
            ManagedTransactionDeltaRequiresDirectBase = 4
        }
        Portable = @{
            ManagedTransactionPortableRejectsReusedPathWithoutCreatingLocks = 3
            ManagedTransactionPortableRequiresEmptyEnrollmentLocks = 5
            ManagedTransactionPortableRefusesForeignProfileOwnership = 2
            ManagedTransactionPortableRechecksOwnershipBeforeFeedPublication = 2
            ManagedTransactionPortableDefersForAnotherWriterAndKeepsTheLatestProfile = 2
            ManagedTransactionPortableRefusesAnUntrustedRootWithoutTouchingData = 5
            ManagedTransactionPortableRejectsBadSignaturesAndPinsTheMarkerAndParents = 1
            ManagedTransactionPortableRejectsRedirectsReadOnlyAndInstallerOverlap = 1
            ManagedTransactionPortableRequiresOptInAndNeverAdoptsAnExistingFolder = 1
            ManagedTransactionPortableRequiresOriginalVolumeAndPathAfterInterruption = 2
        }
        Retention = @{
            ManagedTransactionRetentionConsumesPermissionBeforeDeletion = 3
            ManagedTransactionRetentionCollectsOnlyVerifiedPriorSelection = 1
            ManagedTransactionRetentionRefusesDriftAndUnsettledOwners = 5
        }
        Preservation = @{
            ManagedTransactionSnapshotDefersInconsistentHistory = 6
            ManagedTransactionSnapshotChecksPartialReplay = 13
            ManagedTransactionCarriesAnAcknowledgedStagedInterruptionWithoutGrantingUndo = 2
            ManagedTransactionStagedInterruptionRefusesChangedEvidence = 9
            ManagedTransactionMoveDefersAfterSupervisedLossWithoutRetryingAcceptance = 2
            ManagedTransactionPreservationDefersWithUnclassifiedStage = 1
            ManagedTransactionPreservationKeepsCompactedResultsAfterRollback = 2
            ManagedTransactionPreservedCopyKeepsBothFilesAndTheReviewThroughTrial = 2
            ManagedTransactionPreservationRespectsTheEnrolledReaderBeforeWriting = 1
            ManagedTransactionPreservationRequiresCandidateAndRollbackReaders = 1
            ManagedTransactionPreservationRejectsChangedEvidenceAfterCommit = 4
        }
    }
    if (!$Modes.maintenanceOnly) {
        $required.CrashRecovery = @{
            CatalogInitializationRestartsWithoutLosingTheProposal = 4
            EngineHandoffRecoversAFrozenQueueAfterTheFirstOwnerExits = 3
            MigrationPreservesOperationReceiptAndUndoAcrossRestarts = 14
            CopyHistoryRecoversOnlyCommittedCommandsAndNeverRepeatsARename = 8
            LocalReplaceNeverRepeatsAnInterruptedSwap = 6
            LocalReplaceInterruptedHistoryProtectsEachFileAndBlocksReexecution = 10
            LocalVerifiedMoveInterruptedHistoryNeverReplaysEitherRename = 10
        }
        $required.Publication = @{
            LocalPublicationRechecksAcceptanceBeforeRename = 2
            LocalPublicationRechecksAcceptanceBeforeFolderCreation = 2
            LocalPublicationRechecksTheCommittedStageAfterAWait = 4
            LocalPublicationKeepsTheSourceWhenMoveEvidenceChanges = 2
            LocalPublicationPreservesBothObjectsIfTheExchangeJournalChanges = 3
            LocalPublicationProtectsCopyHistoryBeforeRename = 2
            LocalPublicationProtectsMoveHistoryBeforeRename = 4
            LocalPublicationProtectsReplacementHistoryAtBothRenames = 4
            LocalPublicationProtectsVerifiedMoveHistoryBeforeRestore = 2
            LocalPublicationLeavesHistoryPendingIfEvidenceChangesAfterRename = 4
            LocalPublicationChecksStageAtReceiptCommit = 3
            LocalPublicationChecksReplacementAtReceiptCommit = 3
            LocalPublicationChecksRetiredSourceAtReceiptCommit = 3
        }
        $required.Replay = @{
            CopyRetentionPreservesPinnedReplayAndHistoryAcrossRestarts = 2
            CopyRetentionWaitsForANewOwnerAfterExplicitThaw = 2
            CopyRetentionReplaysFailureEvenWhenDestinationBecomesFree = 2
            CopyRetentionPreservesUnresolvedOrUnprojectedReceipts = 4
            CopyRetentionRequiresUnambiguousProjection = 6
            SharedRefreshProjectsOnlyTheReceiptsAtItsOriginalWatermark = 2
            SharedReplaySurvivesLostAckReplyWithoutDuplicatingHistory = 2
            SharedProjectionBindsColumnsByNameBeforeAcknowledging = 2
            SharedProjectionDoesNotAcknowledgeAlteredHistory = 4
            AcknowledgementRefusesAnInconsistentWriter = 3
            SharedProjectionRefusesAnotherOutcomeForTheSameIntent = 2
            SharedProjectionRechecksTheTicketAfterReadingAPage = 2
            SharedProjectionRefusesAnAckMissingFromTheTicket = 2
            SharedProjectionChecksBothRevisionsOnAnAckOnlyPage = 2
            SharedProjectionRechecksSettledHistory = 9
            SharedProjectionBindsReplayColumnsByName = 2
        }
    }
    if ($Modes.bridge) {
        $required.Bridge = @{
            ManagedTransactionJourneyJ6BridgeRepairAndUpgradeProtectUserData = 2
            ManagedTransactionBridgePreservesChoicesAndLatestReceipt = 3
            ManagedTransactionBridgeChecksTheCompleteSelectedInventory = 3
            ManagedTransactionBridgeBlocksAmbiguousOrUnownedInventoryNames = 11
            ManagedTransactionBridgeRequiresAuthenticatedPredecessorBeforeConsent = 7
            ManagedTransactionBridgeRechecksThePinnedTreeBeforeSwitching = 2
            ManagedTransactionBridgeRefusesBeforeFreezeOrReplacement = 14
            ManagedTransactionBridgeRejectsAnIdenticalCopyOfAnApprovedFile = 6
            ManagedTransactionBridgeReplayRequiresAUsableSelection = 3
            ManagedTransactionBridgeRestartsWithOneRegistration = 9
            ManagedTransactionBridgeShortcutsFollowFeedSelectionAndRollback = 2
            ManagedTransactionBridgeWaitsForNormalExitOrDefersWithoutStoppingTheOwner = 2
            ManagedTransactionDeltaBridgeReplaysOnceAndAcceptsNewWork = 2
        }
    }
    if ($Modes.msi) {
        $required.Msi = @{
            ManagedTransactionMsiPreservesEveryFeatureSelection = 64
            ManagedTransactionMsiRefusesUnrelatedRegistrationAfterRestart = 7
            ManagedTransactionMsiRequiresStableRepairComponents = 1
            ManagedTransactionMsiChecksAgainAfterTransfer = 5
            ManagedTransactionMsiRechecksAnInterruptedHandoff = 2
            ManagedTransactionMsiReconcilesTheRegisteredResultWithoutRepeatingSetup = 4
            ManagedTransactionMsiRejectsIneligibleOffersAndOwners = 18
            ManagedTransactionMsiReportsInstallerOutcomeWithoutPatchingFiles = 8
            ManagedTransactionMsiValidatesWholePayloadBeforeReadingIt = 4
        }
    }
    if ($Modes.soak) {
        $required.Publisher.ManagedTransactionPublisherRequiresReattestedWorker = 2
        $required.WorkerRefresh = @{
            ManagedTransactionWorkerRefreshRechecksOwnerAfterProbe = 3
            ManagedTransactionWorkerRefreshReconcilesLostReply = 2
            ManagedTransactionWorkerRefreshChangesOnlyTheNextInvocation = 2
            ManagedTransactionWorkerRefreshNeverBypassesUnreadableSelection = 2
            ManagedTransactionWorkerRefreshRefusesBeforePublication = 9
        }
    }
    if ($Modes.desktopSmoke) {
        $required.DesktopSmoke = @{
            ManagedTransactionSettingsWindowClosesAndReopensOnTheSameDrain = 1
            ManagedTransactionSettingsSurvivesWindowLossDuringSignedPreparationAndCopy = 1
            WriterModeRejectsConflictingWindowsBeforeStartup = 1
            ClassicWindowShowsNativeMenusAtBothWidths = 1
            ExplorerWindowSubmitsThroughTheRunningEngineExactlyOnce = 1
            ExplorerWindowCopiesMultipleFilesThroughItsPrivateClipboard = 1
            ExplorerWindowCopiesMultipleFilesToTheOtherPane = 1
            ExplorerWindowCopiesFolderContentsIntoMatchingSubfolders = 1
            ExplorerWindowCreatesOneMatchingFolderOnlyAfterConfirmation = 1
            ExplorerWindowReviewsOnlyExistingFilesAndRejectsStaleConsent = 1
            ExplorerWindowReviewsExistingFilesInsideFolderCopies = 1
            ExplorerWindowSkipsAnExistingFileWithoutOfferingUndo = 1
            ExplorerWindowKeepsBothFilesOnlyAfterCurrentConsent = 1
            ExplorerWindowReplacesOnlyAfterCurrentSecondConfirmation = 1
            ExplorerWindowKeepsBothFilesAlongsideAnIndependentCopy = 1
            ExplorerWindowRequiresCurrentConsentForOneEngineMove = 1
            ExplorerWindowMovesOnlyTheReviewedFilesToTheOtherPane = 1
            ExplorerWindowMovesReviewedFolderContentsAndKeepsTheSourceFolders = 1
            ExplorerWindowShowsPartialResultsWhenAQueuedMoveIsCancelled = 1
            ExplorerProcessLossReattachesToOneLiveCopyWithoutSubmittingOrAcknowledging = 1
            ActualWindowLossWhileParkedRestoresOneCompletedCopy = 1
        }
    }
    return $required
}

function Get-PilotTestSummary([xml] $Trx, $Modes) {
    $results = @($Trx.TestRun.Results.UnitTestResult)
    $summary = $Trx.TestRun.ResultSummary
    $counts = $summary.Counters
    $passed = @($results | Where-Object outcome -CEQ 'Passed').Count
    # VSTest can report notExecuted=0 even when individual optional
    # hardware cases are NotExecuted. Count those from the actual rows.
    $skipped = @($results | Where-Object outcome -CEQ 'NotExecuted').Count
    if (!$Modes.delta -or $summary.outcome -cne 'Completed' -or !$passed -or
        $counts.failed -cne '0' -or $counts.total -cne [string]$results.Count -or
        $counts.passed -cne [string]$passed -or $counts.executed -cne [string]$passed -or
        $passed + $skipped -ne $results.Count) {
        throw 'Missing, inconsistent or unsuccessful pilot tests.'
    }
    $methods = [hashtable]::new([StringComparer]::Ordinal)
    foreach ($row in $results) {
        $method = ($row.testName -split '\(', 2)[0]
        if (!$methods.ContainsKey($method)) { $methods[$method] = @() }
        $methods[$method] += $row
    }
    $suites = [ordered]@{}
    foreach ($suite in (Get-PilotScenarioRequirements $Modes).GetEnumerator()) {
        $suites[$suite.Key] = 0
        foreach ($test in $suite.Value.GetEnumerator()) {
            $name = if ($test.Key.Contains('.')) { 'SimpleFile.Tests.' + $test.Key }
                else { 'SimpleFile.Tests.LocalCopyPilotTests.' + $test.Key }
            $cases = $methods[$name]
            $distinct = @($cases.testName | Sort-Object -Unique -CaseSensitive)
            if ($cases.Count -lt $test.Value -or $cases.Count -ne $distinct.Count -or
                ($cases | Where-Object outcome -CNE 'Passed')) {
                throw "Missing, duplicate or skipped $name scenarios."
            }
            $suites[$suite.Key] += $cases.Count
        }
    }
    [ordered]@{
        counts = [ordered]@{ total=$results.Count; passed=$passed; failed=0; skipped=$skipped }
        scenarios = $suites
    }
}
