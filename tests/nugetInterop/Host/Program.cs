#nullable enable
var first = new Bridge.Key(7);
var same = new Bridge.Key(7);
var other = new Bridge.Key(9);
if (!(first == same) || first != same || first == other || !(first != other) ||
    !Bridge.Module.equalKeys(first, same) || Bridge.Module.equalKeys(first, other))
    return 1;

string? missing = Bridge.Module.maybe<string>(null);
int number = Bridge.Module.maybe<int>(41);
int? optional = Bridge.Module.maybe<int?>(null);
if (missing != null || optional.HasValue || number != 41) return 1;

var input = new System.Threading.Tasks.TaskCompletionSource<int>();
var pending = Bridge.Module.nextAsync(input.Task);
if (pending.IsCompleted) return 1;
input.SetResult(41);
int result = await pending;
System.Console.WriteLine(result);
return result == 42 ? 0 : 1;
