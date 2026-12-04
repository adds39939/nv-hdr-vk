using System.Text;

namespace NvHdrVk.Cuda.Tests;

/// <summary>
/// How a driver result becomes an exception. Nothing here needs a GPU: with the driver library present the names and
/// descriptions are the driver's own, without it they are derived from the enum, and both must come out the same.
/// </summary>
public class ErrorNameTests
{
    [Fact]
    public void Every_result_code_has_its_cuda_h_name()
    {
        var wrong = Enum.GetValues<CudaResult>()
            .Select(result => (Expected: "CUDA_" + Snake(result.ToString()), Actual: new CudaException(result, "cuInit").ErrorName))
            .Where(names => names.Expected != names.Actual)
            .Select(names => $"{names.Actual} for {names.Expected}")
            .ToList();
        Assert.True(wrong.Count == 0, string.Join(", ", wrong));
        Assert.Equal("CUDA_SUCCESS", new CudaException(CudaResult.Success, "cuInit").ErrorName);
        Assert.Equal("CUDA_ERROR_HOST_MEMORY_ALREADY_REGISTERED", new CudaException(CudaResult.ErrorHostMemoryAlreadyRegistered, "cuInit").ErrorName);
    }

    [Fact]
    public void An_exception_names_the_call_the_error_and_the_detail()
    {
        var plain = new CudaException(CudaResult.ErrorOutOfMemory, "cuMemAlloc_v2");
        Assert.Equal(CudaResult.ErrorOutOfMemory, plain.Result);
        Assert.Equal("cuMemAlloc_v2", plain.Function);
        Assert.Equal("CUDA_ERROR_OUT_OF_MEMORY", plain.ErrorName);

        // The driver's description when it is there ("out of memory"), the number when it is not.
        Assert.StartsWith("cuMemAlloc_v2: CUDA_ERROR_OUT_OF_MEMORY (", plain.Message, StringComparison.Ordinal);
        Assert.EndsWith(")", plain.Message, StringComparison.Ordinal);

        var detailed = new CudaException(CudaResult.ErrorNotReady, "cuEventElapsedTime", "The end event has not completed.");
        Assert.StartsWith("cuEventElapsedTime: CUDA_ERROR_NOT_READY (", detailed.Message, StringComparison.Ordinal);
        Assert.EndsWith("). The end event has not completed.", detailed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_code_nobody_knows_is_reported_by_its_number()
    {
        var unknown = new CudaException((CudaResult)12345, "cuInit");
        Assert.Equal((CudaResult)12345, unknown.Result);
        Assert.Equal("CUresult 12345", unknown.ErrorName);
        Assert.Equal("cuInit: CUresult 12345 (12345)", unknown.Message);
    }

    [Fact]
    public void An_exception_without_a_result_is_an_unknown_error()
    {
        var inner = new InvalidOperationException("inner");
        foreach (var exception in new[] { new CudaException(), new CudaException("message"), new CudaException("message", inner) })
        {
            Assert.Equal(CudaResult.ErrorUnknown, exception.Result);
            Assert.Equal("CUDA_ERROR_UNKNOWN", exception.ErrorName);
            Assert.Null(exception.Function);
        }

        Assert.Equal("message", new CudaException("message").Message);
        Assert.Same(inner, new CudaException("message", inner).InnerException);
    }

    /// <summary>PascalCase to the C spelling: ErrorInvalidPtx to ERROR_INVALID_PTX.</summary>
    private static string Snake(string name)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]))
            {
                builder.Append('_');
            }

            builder.Append(char.ToUpperInvariant(name[i]));
        }

        return builder.ToString();
    }
}
