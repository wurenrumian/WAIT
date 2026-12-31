using Wait.Cli.Cli;

return await CliDispatcher.RunAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
