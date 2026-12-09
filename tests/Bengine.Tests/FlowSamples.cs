namespace Bengine.Tests;

using Bengine.Enums;
using Bengine.Flows;
using Bengine.Models;
using Bengine.Models.Options;
using Bengine.Models.Options.Validation;
using Index = Bengine.Models.Index;

/// <summary>A small shop schema with CRUD flows on its tables, shared by the flow and API tests.</summary>
internal static class FlowSamples
{
    public static Table Users { get; } = new()
    {
        Name = "users",
        Columns =
        [
            new Column { Name = "id", Type = ColumnTypeOptions.Of(DbDataType.BigInt), Identity = new IdentityOptions { Strategy = IdentityStrategy.Identity } },
            new Column
            {
                Name = "email",
                Type = new ColumnTypeOptions { DataType = DbDataType.VarChar, Length = 320 },
                Validation = new ColumnValidation
                {
                    Kind = ValidationKind.String,
                    String = new StringValidation { MinLength = 3, Pattern = "^[^@]+@[^@]+$", AllowEmpty = false },
                },
            },
            new Column
            {
                Name = "age",
                Type = ColumnTypeOptions.Of(DbDataType.Integer),
                Nullability = Nullability.Nullable,
                Validation = new ColumnValidation { Kind = ValidationKind.Numeric, Numeric = new NumericValidation { MinValue = 0, MaxValue = 150 } },
            },
            new Column { Name = "active", Type = ColumnTypeOptions.Of(DbDataType.Boolean), Default = DefaultValue.Literal("true") },
            new Column { Name = "created_at", Type = ColumnTypeOptions.Of(DbDataType.Timestamp), Default = DefaultValue.CurrentTimestamp },
        ],
        PrimaryKey = new PrimaryKey { Name = "pk_users", ColumnNames = ["id"] },
        Indexes = [new Index { Name = "ux_users_email", Type = IndexType.Unique, Columns = [IndexColumn.Ascending("email")] }],
    };

    public static Table Orders { get; } = new()
    {
        Name = "orders",
        Columns =
        [
            new Column { Name = "id", Type = ColumnTypeOptions.Of(DbDataType.BigInt), Identity = new IdentityOptions { Strategy = IdentityStrategy.Identity } },
            new Column { Name = "user_id", Type = ColumnTypeOptions.Of(DbDataType.BigInt) },
            new Column { Name = "total", Type = new ColumnTypeOptions { DataType = DbDataType.Decimal, Precision = 10, Scale = 2 } },
            new Column { Name = "placed_on", Type = ColumnTypeOptions.Of(DbDataType.Date) },
            new Column { Name = "note", Type = ColumnTypeOptions.Of(DbDataType.Text), Nullability = Nullability.Nullable },
        ],
        PrimaryKey = new PrimaryKey { Name = "pk_orders", ColumnNames = ["id"] },
        ForeignKeys =
        [
            new ForeignKey { Name = "fk_orders_users", Columns = ["user_id"], ReferencedTable = "users", ReferencedColumns = ["id"] },
        ],
    };

    /// <summary>The shop with the CRUD flows of both tables. Orders come first, so creating the tables needs their foreign-key order.</summary>
    public static DatabaseSchema Shop() => new()
    {
        Name = "shop",
        Tables = [Orders, Users],
        Flows = [.. CrudFlows.For(Users), .. CrudFlows.For(Orders)],
    };
}
