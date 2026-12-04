using NvHdrVk.Cli;

// Before anything touches the console: a program started with a standard stream closed must not hand that
// descriptor's number to the next file it opens.
StandardStreams.EnsureOpen();

// Before the SDK is loaded, and before anything is written: this may start the program again (see CudaName).
CudaName.Ensure(args);
return CommandDispatcher.Run(args, CliHost.Real(Console.Out, Console.Error));
