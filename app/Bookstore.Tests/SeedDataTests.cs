using Bookstore.Data;
using Bookstore.Domain.Books;
using Bookstore.Domain.ReferenceData;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Bookstore.Tests;

/// <summary>
/// Covers the seed wiring added to <see cref="ApplicationDbContext.OnModelCreating"/>.
///
/// Assertions read <c>HasData</c> rows straight off the built model rather than querying a
/// live database. The seed either reaches the model or it does not, so model metadata is the
/// shortest path to that answer: fast, and free of provider round-trips. SQLite backs the
/// options only because a context needs a provider; no connection is ever opened. The EF
/// in-memory provider is deliberately avoided — it ignores the relational semantics this
/// model encodes.
/// </summary>
public class SeedDataTests
{
    private const int ExpectedReferenceDataCount = 24;
    private const int ExpectedBookCount = 8;

    /// <summary>
    /// The model is built once for the class. Every DbContext use in the application goes
    /// through the same build, including EF's model validation, so a build failure here is a
    /// failure everywhere.
    /// </summary>
    private static readonly Lazy<IModel> LazyModel = new(BuildModel);

    private static IModel BuildModel()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        using var context = new ApplicationDbContext(options);

        // The runtime model is read-optimized and drops seed rows; the design-time model is the
        // one that carries them, and it is also the model EF tooling projects into a migration.
        return context.GetService<IDesignTimeModel>().Model;
    }

    /// <summary>
    /// The headline check: the seed has to produce a model EF will accept. Stated separately
    /// from the content assertions so a validation failure reads as one diagnosis rather than
    /// four unrelated-looking failures.
    /// </summary>
    [Fact]
    public void SeededModel_PassesEfModelValidation()
    {
        var failure = Record.Exception(() => _ = LazyModel.Value);

        Assert.True(
            failure is null,
            "Building the model with the seed wired in failed validation, which fails every " +
            $"DbContext use and every EF tooling command with it: {failure?.Message}");
    }

    [Fact]
    public void ReferenceData_SeedsExpectedCountWithSequentialIds()
    {
        var ids = SeedRows(typeof(ReferenceDataItem))
            .Select(row => IntValue(row, "Id"))
            .OrderBy(id => id)
            .ToArray();

        Assert.Equal(ExpectedReferenceDataCount, ids.Length);
        Assert.Equal(Enumerable.Range(1, ExpectedReferenceDataCount), ids);
    }

    [Fact]
    public void Book_SeedsExpectedCountWithSequentialIds()
    {
        var ids = SeedRows(typeof(Book))
            .Select(row => IntValue(row, "Id"))
            .OrderBy(id => id)
            .ToArray();

        Assert.Equal(ExpectedBookCount, ids.Length);
        Assert.Equal(Enumerable.Range(1, ExpectedBookCount), ids);
    }

    /// <summary>
    /// Guards the source of the foreign-key theory below: if a relationship were dropped from
    /// <c>OnModelCreating</c> the theory would silently stop covering it, so the shape of the
    /// model is asserted here instead.
    /// </summary>
    [Fact]
    public void Book_HasFourReferenceDataForeignKeys()
    {
        Assert.Equal(
            new[] { "BookTypeId", "ConditionId", "GenreId", "PublisherId" },
            ReferenceDataForeignKeys().Select(fk => fk.PropertyName).ToArray());
    }

    [Theory]
    [MemberData(nameof(SeededBookForeignKeyData))]
    public void SeededBookForeignKey_ResolvesToSeededReferenceItemOfMatchingType(
        int bookId,
        string foreignKeyProperty,
        int foreignKeyValue,
        ReferenceDataType expectedDataType)
    {
        var referenceItems = SeededReferenceDataById();

        Assert.True(
            referenceItems.TryGetValue(foreignKeyValue, out var item),
            $"Book {bookId}.{foreignKeyProperty} = {foreignKeyValue} matches no seeded reference data item.");

        Assert.Equal(expectedDataType, item.DataType);
    }

    /// <summary>
    /// One case per seeded book per reference-data foreign key. Both the book set and the
    /// foreign-key set come from the model, and the expected <see cref="ReferenceDataType"/> is
    /// derived from the foreign-key property name (<c>PublisherId</c> → <c>Publisher</c>) rather
    /// than from hardcoded ID bands, so the theory keeps verifying the data instead of restating
    /// it when seed content changes. Unreferenced reference rows are fine and not asserted on:
    /// IDs 23 and 24 are seeded publishers no book uses.
    /// </summary>
    public static TheoryData<int, string, int, ReferenceDataType> SeededBookForeignKeyData()
    {
        var data = new TheoryData<int, string, int, ReferenceDataType>();
        var foreignKeys = ReferenceDataForeignKeys();

        foreach (var row in SeedRows(typeof(Book)).OrderBy(row => IntValue(row, "Id")))
        {
            var bookId = IntValue(row, "Id");

            foreach (var foreignKey in foreignKeys)
            {
                data.Add(bookId, foreignKey.PropertyName, IntValue(row, foreignKey.PropertyName), foreignKey.ExpectedDataType);
            }
        }

        return data;
    }

    private static IReadOnlyList<(string PropertyName, ReferenceDataType ExpectedDataType)> ReferenceDataForeignKeys()
    {
        var book = LazyModel.Value.FindEntityType(typeof(Book));
        Assert.NotNull(book);

        return book.GetForeignKeys()
            .Where(fk => fk.PrincipalEntityType.ClrType == typeof(ReferenceDataItem))
            .Select(fk => fk.Properties.Single().Name)
            .Select(name => (
                PropertyName: name,
                ExpectedDataType: Enum.Parse<ReferenceDataType>(
                    name.EndsWith("Id", StringComparison.Ordinal) ? name[..^2] : name)))
            .OrderBy(fk => fk.PropertyName, StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyDictionary<int, (int Id, ReferenceDataType DataType)> SeededReferenceDataById() =>
        SeedRows(typeof(ReferenceDataItem))
            .Select(row => (Id: IntValue(row, "Id"), DataType: DataTypeValue(row, "DataType")))
            .ToDictionary(item => item.Id);

    private static IReadOnlyList<IDictionary<string, object?>> SeedRows(Type clrType)
    {
        var entityType = LazyModel.Value.FindEntityType(clrType);
        Assert.NotNull(entityType);

        return entityType.GetSeedData().ToList();
    }

    private static int IntValue(IDictionary<string, object?> row, string propertyName)
    {
        Assert.True(row.TryGetValue(propertyName, out var value), $"Seed row has no '{propertyName}' value.");
        Assert.NotNull(value);

        return Convert.ToInt32(value);
    }

    private static ReferenceDataType DataTypeValue(IDictionary<string, object?> row, string propertyName)
    {
        Assert.True(row.TryGetValue(propertyName, out var value), $"Seed row has no '{propertyName}' value.");
        Assert.NotNull(value);

        // Read with CLR values, so this is the enum itself; the numeric form is tolerated in
        // case the model ever hands back converted provider values.
        return value is ReferenceDataType dataType
            ? dataType
            : (ReferenceDataType)Convert.ToInt32(value);
    }
}
