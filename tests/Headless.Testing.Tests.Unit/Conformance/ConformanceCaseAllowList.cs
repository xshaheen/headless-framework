// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests.Conformance;

/// <summary>A conformance case a provider class deliberately does not run, and why.</summary>
/// <param name="ProviderClass">The concrete provider test class that inherits the case.</param>
/// <param name="Case">The harness case method name.</param>
/// <param name="Reason">Why this provider cannot or need not run the case. Must name a real capability gap.</param>
internal sealed record ConformanceSkip(string ProviderClass, string Case, string Reason);

/// <summary>
/// Every harness case some provider class does not run. <see cref="ConformanceCoverageTests"/> fails on any
/// un-run case missing from this list and on any entry that no longer matches an un-run case.
/// </summary>
internal static class ConformanceCaseAllowList
{
    public static readonly IReadOnlyList<ConformanceSkip> Entries =
    [
        new(
            "HybridCacheConformanceTests",
            "should_report_no_expiration_when_upsert_duration_is_max_value",
            "The hybrid cache reports the L1 entry's remaining time, and HybridCacheOptions.DefaultLocalExpiration caps L1 retention, so a never-expiring entry reports that cap instead of null. The InMemory and Redis classes, its two tiers, run the case."
        ),
        new(
            "HybridCacheConformanceTests",
            "should_report_no_expiration_when_set_entry_stamps_are_max_value",
            "The hybrid cache reports the L1 entry's remaining time, and HybridCacheOptions.DefaultLocalExpiration caps L1 retention, so a never-expiring entry reports that cap instead of null. The InMemory and Redis classes, its two tiers, run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_return_a_row_committed_late_inside_the_overlap_window",
            "The in-memory store has no transactions: every write is visible when it is stamped, so no row can commit after a later one and the overlap window has nothing late to catch."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_store_the_poison_cause_when_a_claim_cannot_read_a_stored_row",
            "The in-memory store keeps envelopes as objects and never deserializes stored text in its retry claim, so no stored row can be unreadable to it."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_mark_null_envelope_as_poison_and_return_healthy_row_on_delayed_claim",
            "The in-memory store keeps envelopes as objects and never deserializes stored text in its delayed claim, so no stored row can be unreadable to it."
        ),
        new(
            "AmazonSqsConsumerClientHarnessTests",
            "should_delegate_commit_callback_value",
            "SQS settles by the in-flight receipt-handle state the consumer handed out, so the case's arbitrary object sender cannot be a settlement value; AmazonSqsConsumerClientConformanceTests covers broker-observed commit with a real receipt handle."
        ),
        new(
            "AmazonSqsConsumerClientHarnessTests",
            "should_delegate_reject_callback_value",
            "SQS settles by the in-flight receipt-handle state the consumer handed out, so the case's arbitrary object sender cannot be a settlement value; AmazonSqsConsumerClientConformanceTests covers broker-observed reject with a real receipt handle."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_admit_a_blocked_admission_when_the_enlisted_winner_rolls_back",
            "Needs an enlisted admission that a rollback undoes; the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_clear_the_recovery_point_when_the_operation_completes",
            "Records and completes inside a unit of work; the cache provider refuses enlistment. The provider's own tests cover the autonomous form."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_commit_and_roll_back_enlisted_tag_and_result_replacement_atomically",
            "Tags and replaces inside a unit of work; the cache provider refuses enlistment. The shared conformance suite covers the autonomous form."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_draw_a_higher_generation_after_the_record_was_purged",
            "Asserts that PurgeAsync deletes the record; the cache's own entry expiry is the purge. The provider's own tests cover re-admission after the entry is gone."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_hand_a_takeover_the_last_recovery_point_the_crashed_attempt_committed",
            "Records a recovery point inside a unit of work; the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_keep_a_live_attempt_record_past_retention_until_its_lease_expires",
            "Asserts that PurgeAsync deletes the record; the cache's own entry expiry is the purge."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_leave_no_record_when_an_enlisted_admission_rolls_back",
            "Needs an enlisted admission that a rollback undoes; the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_make_an_admission_wait_for_an_enlisted_fence_and_then_replay",
            "FenceAsync is enlisted-only, and a cache holds no lock for an admission to wait on."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_not_deadlock_admissions_racing_an_enlisted_fence_then_complete",
            "FenceAsync is enlisted-only and the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_not_expose_a_recovery_point_whose_unit_rolled_back",
            "Needs an enlisted recovery point that a rollback undoes; the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_peek_without_waiting_on_an_uncommitted_write_to_the_record",
            "Needs an uncommitted enlisted write; the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_inspect_without_waiting_on_an_uncommitted_write_to_the_record",
            "Needs an uncommitted enlisted write; the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_purge_only_records_past_retention_whose_lease_is_not_live",
            "The cache's own entry expiry is the purge, so PurgeAsync deletes nothing by design."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_purge_records_from_the_retention_service",
            "Asserts that the retention service deletes the record; the cache's own entry expiry is the purge."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_refuse_a_fence_in_a_long_enlisted_unit_once_the_lease_expired",
            "FenceAsync is enlisted-only and the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_refuse_a_store_write_whose_lease_expired_as_a_stale_admission",
            "Writes the store inside a caller's unit, and the cache provider refuses enlistment."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_refuse_a_recovery_point_from_an_attempt_that_lost_the_key_and_write_nothing",
            "Ends with an enlisted recovery point; the cache provider refuses enlistment. The provider's own tests cover the autonomous refusals."
        ),
        new(
            "CacheIdempotencyConformanceTests",
            "should_serialize_parallel_enlisted_admissions_and_replay_the_winner",
            "Admits through unit.Idempotency; a cache cannot commit or roll back with a unit of work, so the provider refuses enlistment."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_expire_terminal_poison_inbox_and_allow_readmission",
            "The in-memory store keeps envelopes as live objects rather than serialized rows, so there is no persisted envelope to corrupt into a poison row."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_store_rows_under_v1_and_pick_them_up",
            "The in-memory store keeps no version with a row, so no row can carry another one; the relational storages run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_leave_rows_of_another_stored_version_until_the_upgrade_statements_run",
            "The in-memory store keeps no version with a row, so no row can carry another one; the relational storages run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_not_block_a_keyed_row_behind_an_earlier_row_of_another_version",
            "The in-memory store keeps no version with a row, so no row can carry another one; the relational storages run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_stamp_reserved_and_renewed_leases_from_the_database_clock",
            "The in-memory store has no database clock separate from the node's, so there is no skew between them to observe; the relational storages run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_stamp_bulk_leases_and_renewals_from_the_database_clock",
            "The in-memory store has no database clock separate from the node's, so there is no skew between them to observe; the relational storages run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_complete_every_received_row_inside_the_transaction_or_report_the_row_that_moved",
            "The in-memory store has no transactions and does not implement transactional inbox completion, so there is no caller transaction for the batch to join or roll back; the relational storages run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_probe_a_batch_commit_from_its_completed_rows",
            "The in-memory store has no transactions, so no batch commit can be ambiguous and it implements no commit probe; the relational storages run the case."
        ),
        new(
            "InMemoryDataStorageTests",
            "should_probe_an_all_failed_batch_commit_from_its_settle_witness",
            "The in-memory store has no transactions, so no batch commit can be ambiguous and it implements no commit probe; the relational storages run the case."
        ),
        new(
            "InMemoryDistributedLockTests",
            "should_fire_handle_lost_token_when_lock_holding_connection_dies",
            "The in-process lock has no backing connection to kill."
        ),
        new(
            "InMemoryDistributedLockTests",
            "should_not_renew_after_lock_holding_connection_dies",
            "The in-process lock has no backing connection to kill."
        ),
        new(
            "InMemoryLeasesConformanceTests",
            "should_mark_only_an_observed_unit_non_retryable_and_only_for_writes",
            "The in-memory store has no database connection to enlist a unit of work on, so there is no observed unit to mark."
        ),
        new(
            "InMemoryLeasesConformanceTests",
            "should_refuse_a_unit_on_another_database_before_any_statement",
            "The in-memory store has no database, so a unit on another database cannot exist."
        ),
        new(
            "InMemoryLeasesConformanceTests",
            "should_read_the_status_on_the_callers_connection_and_hand_it_back_as_passed",
            "The in-memory store has no database, so there is no caller's connection to read on; it ignores the connection argument."
        ),
        new(
            "InMemoryLeasesConformanceTests",
            "should_read_the_status_inside_the_callers_transaction_and_refuse_a_foreign_one",
            "The in-memory store has no database, so there is no caller's transaction to read inside; it ignores the transaction argument."
        ),
        new(
            "InMemoryLeasesConformanceTests",
            "should_refuse_a_callers_connection_to_another_database_before_any_statement",
            "The in-memory store has no database, so a caller's connection to another database cannot exist."
        ),
        new(
            "InMemoryLeasesConformanceTests",
            "should_read_the_current_attempt_on_the_callers_connection_and_hand_it_back_as_passed",
            "The in-memory store has no database, so there is no caller's connection to read on; it ignores the connection argument."
        ),
        new(
            "InMemoryLeasesConformanceTests",
            "should_judge_listed_expiry_by_the_database_clock_whatever_the_application_clock",
            "The injected TimeProvider is the in-memory store's clock authority by design, so there is no separate application clock to ignore."
        ),
        new(
            "PostgreSqlDistributedLockConformanceTests",
            "should_get_expiration_for_locked_resource",
            "A PostgreSQL advisory lock is session-scoped with no lease, so expiration is always null."
        ),
        new(
            "PostgreSqlDistributedLockConformanceTests",
            "should_get_lock_info_for_locked_resource",
            "A PostgreSQL advisory lock is session-scoped with no lease, so TimeToLive is always null."
        ),
        new(
            "PostgreSqlDistributedLockConformanceTests",
            "should_timeout_when_try_to_lock_acquired_resource",
            "Relies on TTL expiry freeing an undisposed lock; a session-scoped advisory lock is held for the connection lifetime and never expires."
        ),
        new(
            "PostgresReaderWriterLockConformanceTests",
            "should_auto_extend_write_lock",
            "A PostgreSQL advisory lock is session-scoped with no lease, so there is nothing to auto-extend and the renewal count stays zero."
        ),
        new(
            "PostgresReaderWriterLockConformanceTests",
            "should_fire_handle_lost_token_when_read_lock_ttl_expires",
            "A PostgreSQL advisory lock is session-scoped with no lease, so there is no TTL to expire."
        ),
        new(
            "PostgresReaderWriterLockConformanceTests",
            "should_fire_handle_lost_token_when_write_lock_ttl_expires",
            "A PostgreSQL advisory lock is session-scoped with no lease, so there is no TTL to expire."
        ),
        new(
            "PostgresReaderWriterLockConformanceTests",
            "should_prefer_queued_writer_over_new_reader",
            "Writer preference relies on a queued-writer marker that only the Redis provider keeps; the provider puts no such marker on a PostgreSQL advisory lock, so a new reader is granted while a writer waits."
        ),
        new(
            "RabbitMqConsumerClientHarnessTests",
            "should_delegate_commit_callback_value",
            "RabbitMQ settles by the ulong delivery tag the consumer handed out, so the case's arbitrary object sender cannot be a settlement value; RabbitMqConsumerClientConformanceTests covers broker-observed commit with a real tag."
        ),
        new(
            "RabbitMqConsumerClientHarnessTests",
            "should_delegate_reject_callback_value",
            "RabbitMQ settles by the ulong delivery tag the consumer handed out, so the case's arbitrary object sender cannot be a settlement value; RabbitMqConsumerClientConformanceTests covers broker-observed reject with a real tag."
        ),
        new(
            "RedisDistributedLockConformanceTests",
            "should_fire_handle_lost_token_when_lock_holding_connection_dies",
            "A Redis lock is a TTL lease key, not a session-scoped lock, so no connection holds it and its loss is detected by lease expiry instead."
        ),
        new(
            "RedisDistributedLockConformanceTests",
            "should_not_renew_after_lock_holding_connection_dies",
            "A Redis lock is a TTL lease key, not a session-scoped lock, so no connection holds it and its loss is detected by lease expiry instead."
        ),
        new(
            "SqlServerDistributedLockConformanceTests",
            "should_get_expiration_for_locked_resource",
            "A SQL Server application lock is session-scoped with no lease, so expiration is always null."
        ),
        new(
            "SqlServerDistributedLockConformanceTests",
            "should_get_lock_info_for_locked_resource",
            "A SQL Server application lock is session-scoped with no lease, so TimeToLive is always null."
        ),
        new(
            "SqlServerDistributedLockConformanceTests",
            "should_timeout_when_try_to_lock_acquired_resource",
            "Relies on TTL expiry freeing an undisposed lock; a session-scoped application lock is held for the connection lifetime and never expires."
        ),
        new(
            "SqlServerIdempotencyConformanceTests",
            "should_peek_without_waiting_on_an_uncommitted_write_to_the_record",
            "Without read committed snapshot isolation a plain READ COMMITTED read waits on an uncommitted write's exclusive row lock; SqlServerRcsiIdempotencyConformanceTests runs this case on an RCSI database."
        ),
        new(
            "SqlServerIdempotencyConformanceTests",
            "should_inspect_without_waiting_on_an_uncommitted_write_to_the_record",
            "Without read committed snapshot isolation a plain READ COMMITTED read waits on an uncommitted write's exclusive row lock; SqlServerRcsiIdempotencyConformanceTests runs this case on an RCSI database."
        ),
        new(
            "SqlServerLeasesConformanceTests",
            "should_read_the_status_without_waiting_on_an_uncommitted_write_to_the_lease",
            "Without read committed snapshot isolation a plain READ COMMITTED read waits on an uncommitted write's exclusive row lock; SqlServerRcsiLeasesConformanceTests runs this case on an RCSI database."
        ),
        new(
            "SqlServerReaderWriterLockConformanceTests",
            "should_auto_extend_write_lock",
            "A SQL Server application lock is session-scoped with no lease, so there is nothing to auto-extend and the renewal count stays zero."
        ),
        new(
            "SqlServerReaderWriterLockConformanceTests",
            "should_fire_handle_lost_token_when_read_lock_ttl_expires",
            "A SQL Server application lock is session-scoped with no lease, so there is no TTL to expire."
        ),
        new(
            "SqlServerReaderWriterLockConformanceTests",
            "should_fire_handle_lost_token_when_write_lock_ttl_expires",
            "A SQL Server application lock is session-scoped with no lease, so there is no TTL to expire."
        ),
        new(
            "SqlServerReaderWriterLockConformanceTests",
            "should_prefer_queued_writer_over_new_reader",
            "Writer preference relies on a queued-writer marker that only the Redis provider keeps; the provider puts no such marker on a SQL Server application lock, so a new reader is granted while a writer waits."
        ),
        new(
            "SqliteCronMaterializationTests",
            "bulk_reads_definitions_once_after_ordered_locks",
            "Observes or faults the provider's commands, and Microsoft.Data.Sqlite publishes no command events. The PostgreSQL and SQL Server classes run the case."
        ),
        new(
            "SqliteCronMaterializationTests",
            "empty_batch_issues_no_definition_commands",
            "Observes or faults the provider's commands, and Microsoft.Data.Sqlite publishes no command events. The PostgreSQL and SQL Server classes run the case."
        ),
        new(
            "SqliteCronMaterializationTests",
            "retry_rebuilds_context_candidates_and_definition_snapshots",
            "Observes or faults the provider's commands, and Microsoft.Data.Sqlite publishes no command events. The PostgreSQL and SQL Server classes run the case."
        ),
        new(
            "SqliteCronMaterializationTests",
            "definition_edit_waits_until_the_complete_snapshot_batch_commits",
            "Observes or faults the provider's commands, and Microsoft.Data.Sqlite publishes no command events. The PostgreSQL and SQL Server classes run the case."
        ),
        new(
            "SqliteDialectConformanceTests",
            "should_retry_engine_chosen_deadlock_victims_and_apply_each_call_once",
            "SQLite begins every write transaction IMMEDIATE and admits one writer per database file, so two transactions never hold one row each and wait on the other: the engine cannot choose a deadlock victim."
        ),
        new(
            "SqliteDialectConformanceTests",
            "should_surface_the_deadlock_after_the_attempt_cap_and_apply_nothing",
            "SQLite begins every write transaction IMMEDIATE and admits one writer per database file, so no deadlock can be forced on any attempt; busy waits are covered by the SQLite dialect's own tests."
        ),
        new(
            "SqliteFencedRowsConformanceTests",
            "should_skip_a_row_another_transaction_claimed_without_waiting_for_it",
            "SQLite has no row locks: a claim takes the database write lock, so a second claimer waits for the first to commit instead of skipping its rows; should_claim_only_what_an_open_claim_left_once_it_commits covers that serialization."
        ),
        new(
            "SqliteLeasesConformanceTests",
            "should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit",
            "The case keeps two claiming units open at once, and SQLite admits one write transaction per database file, so the second unit's begin waits for the first to end."
        ),
        new(
            "AwsPostgreSqlMessagingIntegrationTests",
            "should_publish_headers_only_callback_response",
            "The case's callback response has an empty body, and Amazon SNS rejects an empty message body at the protocol boundary."
        ),
        new(
            "AwsPostgreSqlMessagingIntegrationTests",
            "should_publish_typed_null_callback_response",
            "The case's callback response has an empty body, and Amazon SNS rejects an empty message body at the protocol boundary."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_chain_callback_when_response_sets_next_callback_header",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_complete_message_lifecycle",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_drop_set_response_when_callback_name_is_absent",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_fail_consume_when_callback_response_cannot_serialize",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_handle_consumer_exception",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_invoke_consumer_handler_on_message",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_isolate_callback_controls_between_fanout_subscribers",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_process_multiple_messages_concurrently",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_and_consume_message_end_to_end",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_callback_response_for_bus_request",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_callback_response_for_queue_request",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_delayed_message",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_headers_only_callback_response",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_message_with_headers",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_one_callback_response_per_fanout_subscriber",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_publish_typed_null_callback_response",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_remove_callback_even_when_response_is_set",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_retry_failed_message",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_rewrite_callback_when_response_is_set",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
        new(
            "KafkaPostgreSqlMessagingIntegrationTests",
            "should_store_received_message_in_storage",
            "Kafka offers only the Queue lane, and the case publishes on the Bus lane through IBus; the suite's own [Fact] scenarios cover Kafka end to end on the Queue lane."
        ),
    ];
}
