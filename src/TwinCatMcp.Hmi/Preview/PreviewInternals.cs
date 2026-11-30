using System.Runtime.CompilerServices;

// The members of HmiPreviewPage that take JavaScript (EvaluateAsync, WaitForAsync, AddInitScriptAsync) are internal
// so that only the preview tools, which build scripts from fixed templates and validated names, can reach them.
[assembly: InternalsVisibleTo("TwinCatMcp.Automation")]
