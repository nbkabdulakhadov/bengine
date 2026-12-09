namespace Bengine.Enums;

/// <summary>
/// What a step of a flow does.
/// </summary>
public enum FlowStepKind
{
    /// <summary>Checks the request body against the table's columns: required values, types, lengths, and validation rules.</summary>
    Validate,

    /// <summary>Reads a page of rows, filtered and sorted by the query string.</summary>
    List,

    /// <summary>Reads the one row that matches; the flow answers 404 when there is none.</summary>
    Find,

    /// <summary>Inserts a row from the request body and reads it back.</summary>
    Insert,

    /// <summary>Updates the row that matches from the request body and reads it back; 404 when there is none.</summary>
    Update,

    /// <summary>Deletes the row that matches; 404 when there is none.</summary>
    Delete,

    /// <summary>Answers the request with a status and the result of the step before it.</summary>
    Return,
}
