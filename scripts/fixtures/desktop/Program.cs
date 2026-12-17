using System.Text.Json;
if (!File.Exists("../.sumafile-ui-smoke")) return 99;
using var proof = new FileStream("invocation.json", FileMode.CreateNew);
JsonSerializer.Serialize(proof, args);
return 0;