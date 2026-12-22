using Dapper;
using Preconic.Calc;
using Preconic.Infrastructure;
using Preconic.Models;
using Preconic.Proposal;

namespace Preconic.Services;

/// <summary>Queries and helpers shared by the documents endpoints and other parts of the API.</summary>
public static class DocumentService
{
    internal const long MaxUpload = 50L * 1024 * 1024;
}
