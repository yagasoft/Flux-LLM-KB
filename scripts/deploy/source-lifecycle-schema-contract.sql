DECLARE @columns TABLE (ObjectId int, ColumnName sysname);
DECLARE @source int = OBJECT_ID(N'dbo.SourceRevisions', N'U');
DECLARE @pipeline int = OBJECT_ID(N'dbo.PipelineRecords', N'U');
INSERT @columns VALUES
    (@source, N'Id'), (@source, N'SourceRootId'), (@source, N'OriginKind'), (@source, N'SuppressedAtUtc'),
    (@pipeline, N'SourceRevisionId'), (@pipeline, N'IsDeleted'), (@pipeline, N'CheckpointSupersededAtUtc');

DECLARE @shape nvarchar(max) = (
    SELECT
        (SELECT OBJECT_NAME(c.object_id) AS [table], c.name, ty.name AS [type], ty.is_user_defined,
            c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed, c.is_hidden,
            c.generated_always_type, c.collation_name, dc.definition AS [default]
         FROM @columns e
         JOIN sys.columns c ON c.object_id=e.ObjectId AND c.name=e.ColumnName
         JOIN sys.types ty ON ty.user_type_id=c.user_type_id
         LEFT JOIN sys.default_constraints dc ON dc.object_id=c.default_object_id
         ORDER BY OBJECT_NAME(c.object_id), c.name FOR JSON PATH, INCLUDE_NULL_VALUES) AS columns,
        (SELECT OBJECT_NAME(i.object_id) AS [table], i.name, i.type, i.is_unique, i.is_unique_constraint,
            i.is_disabled, i.is_hypothetical, i.ignore_dup_key, i.has_filter, i.filter_definition,
            (SELECT c.name, ic.key_ordinal, ic.is_descending_key, ic.is_included_column
             FROM sys.index_columns ic
             JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
             WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id
             ORDER BY ic.index_column_id FOR JSON PATH) AS columns
         FROM sys.indexes i
         WHERE (i.object_id=@source AND i.name=N'IX_SourceRevisions_SuppressedPhysical')
            OR (i.object_id=@pipeline AND i.name=N'IX_PipelineRecords_SourceRevisionId')
         ORDER BY OBJECT_NAME(i.object_id), i.name FOR JSON PATH, INCLUDE_NULL_VALUES) AS indexes,
        (SELECT name, definition, is_disabled, is_not_trusted, is_not_for_replication
         FROM sys.check_constraints
         WHERE parent_object_id=@pipeline AND name=N'CK_PipelineRecords_CheckpointSuperseded'
         FOR JSON PATH, INCLUDE_NULL_VALUES) AS checks
    FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
);
SELECT @shape;
