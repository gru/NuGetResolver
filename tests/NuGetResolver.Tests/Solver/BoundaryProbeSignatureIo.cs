using System.Text.Json;

namespace NuGetResolver.Tests.Solver;

// Контрольный «нарушитель» границ для SolverBoundaryTests: запрещённые типы — только в сигнатурах и полях, тела
// методов чисты, поэтому IL-просмотр их не видит. Ни один член никогда не вызывается: тесты только читают отражение.
internal sealed class BoundaryProbeSignatureIo
{
    private BoundaryProbeSignatureIo()
    {
        Client = null;
        Cancellation = null;
        Token = default;
    }

    internal static readonly System.IO.Stream? UninitialisedStream = null;

    internal System.Net.Http.HttpClient? Client;

    internal System.Threading.CancellationTokenSource? Cancellation;

    internal System.Threading.CancellationToken Token;

    internal System.IO.Stream Open() => System.IO.Stream.Null;

    internal int Read(System.IO.Stream stream) => stream is null ? 0 : 1;

    internal void Send(System.Net.Http.HttpClient client, JsonSerializerOptions options)
    {
    }

    internal Task WaitAsync(Task task) => task;

    internal List<System.IO.FileStream> Streams => [];
}
