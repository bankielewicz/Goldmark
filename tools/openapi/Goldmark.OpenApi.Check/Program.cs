// The breaking-change check's entry point; tools/openapi/check-breaking.sh documents its arguments and exit codes.
return Goldmark.OpenApi.Breaking.BreakingChangeCheck.Run(args, Console.Out, Console.Error);
