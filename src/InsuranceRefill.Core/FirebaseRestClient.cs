using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InsuranceRefill.Core;

public sealed record FirebaseIdentity(string UserId,string Email,string IdToken,string RefreshToken,int ExpiresIn);
public sealed record FirebaseCloudUserProfile(string Role,string Branch,bool Enabled);
public sealed record FirestoreDocument(string Name,JsonObject Fields);

public sealed class FirebaseRestClient(FirebaseDesktopOptions options,HttpClient? httpClient=null)
{
    private readonly HttpClient _http=httpClient??new HttpClient{Timeout=TimeSpan.FromSeconds(45)};
    private string DocumentsUrl=>$"https://firestore.googleapis.com/v1/projects/{options.ProjectId}/databases/(default)/documents";

    public async Task<FirebaseIdentity> SignInAsync(string email,string password,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(email)||string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("Cloud email and password are required.");
        var url=$"https://identitytoolkit.googleapis.com/v1/accounts:signInWithPassword?key={Uri.EscapeDataString(options.ApiKey)}";
        var payload=new{email,password,returnSecureToken=true};
        using var response=await _http.PostAsync(url,Json(payload),ct);
        var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firebase sign-in failed: {FriendlyError(body)}");
        using var doc=JsonDocument.Parse(body);var root=doc.RootElement;
        return new FirebaseIdentity(root.GetProperty("localId").GetString()??"",
            root.GetProperty("email").GetString()??email,
            root.GetProperty("idToken").GetString()??"",
            root.GetProperty("refreshToken").GetString()??"",
            int.TryParse(root.GetProperty("expiresIn").GetString(),out var seconds)?seconds:3600);
    }

    public async Task<FirebaseCloudUserProfile?> GetUserProfileAsync(string userId,string idToken,CancellationToken ct=default)
    {
        var fields=await GetDocumentAsync($"desktopPortalUsers/{Uri.EscapeDataString(userId)}",idToken,ct);
        if(fields is null)return null;
        return new FirebaseCloudUserProfile(
            fields["role"]?.GetValue<string>()??"",
            fields["branch"]?.GetValue<string>()??"",
            fields["enabled"]?.GetValue<bool>()??false);
    }

    public async Task<JsonObject?> GetDocumentAsync(string documentPath,string idToken,CancellationToken ct=default)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,$"{DocumentsUrl}/{CleanPath(documentPath)}");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
        using var response=await _http.SendAsync(request,ct);
        if(response.StatusCode==HttpStatusCode.NotFound)return null;
        var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firestore read failed: {FriendlyError(body)}");
        var fields=JsonNode.Parse(body)?["fields"]?.AsObject();
        return fields is null?null:DecodeFields(fields);
    }

    public async Task<IReadOnlyList<FirestoreDocument>> ListDocumentsAsync(string collectionPath,string idToken,CancellationToken ct=default)
    {
        var result=new List<FirestoreDocument>();string? pageToken=null;
        do
        {
            var url=$"{DocumentsUrl}/{CleanPath(collectionPath)}?pageSize=1000";
            if(!string.IsNullOrEmpty(pageToken))url+="&pageToken="+Uri.EscapeDataString(pageToken);
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
            using var response=await _http.SendAsync(request,ct);var body=await response.Content.ReadAsStringAsync(ct);
            if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firestore list failed: {FriendlyError(body)}");
            var root=JsonNode.Parse(body)?.AsObject();
            if(root?["documents"] is JsonArray docs)
                foreach(var item in docs.OfType<JsonObject>())
                    result.Add(new FirestoreDocument(item["name"]?.GetValue<string>()??"",DecodeFields(item["fields"]?.AsObject()??new JsonObject())));
            pageToken=root?["nextPageToken"]?.GetValue<string>();
        }while(!string.IsNullOrEmpty(pageToken));
        return result;
    }

    public async Task PatchDocumentAsync(string documentPath,JsonObject fields,string idToken,CancellationToken ct=default)
    {
        var payload=new JsonObject{["fields"]=fields.DeepClone()};
        using var request=new HttpRequestMessage(HttpMethod.Patch,$"{DocumentsUrl}/{CleanPath(documentPath)}")
        {Content=Json(payload)};
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
        using var response=await _http.SendAsync(request,ct);var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firestore write failed: {FriendlyError(body)}");
    }

    public async Task<IReadOnlyList<JsonObject>> ReadChunkItemsAsync(string collectionPath,string idToken,CancellationToken ct=default)
    {
        var docs=await ListDocumentsAsync(collectionPath,idToken,ct);var result=new List<JsonObject>();
        foreach(var doc in docs)
        {
            if(doc.Fields["items"] is not JsonArray values)continue;
            foreach(var value in values.OfType<JsonObject>())result.Add((JsonObject)value.DeepClone());
        }
        return result;
    }

    public static JsonObject EncodeFields(IEnumerable<KeyValuePair<string,object?>> fields)
    {
        var result=new JsonObject();
        foreach(var pair in fields)result[pair.Key]=EncodeValue(pair.Value);
        return result;
    }

    public static JsonObject EncodeMap(JsonObject values)
    {
        var fields=new JsonObject();foreach(var pair in values)fields[pair.Key]=EncodeValue(pair.Value);
        return new JsonObject{["mapValue"]=new JsonObject{["fields"]=fields}};
    }

    public static JsonObject EncodeArray(IEnumerable<JsonObject> values)
    {
        var array=new JsonArray();foreach(var value in values)array.Add(EncodeMap(value));
        return new JsonObject{["arrayValue"]=new JsonObject{["values"]=array}};
    }

    public static JsonObject DecodeFields(JsonObject fields)
    {
        var result=new JsonObject();foreach(var pair in fields)result[pair.Key]=DecodeValue(pair.Value);
        return result;
    }

    private static JsonNode EncodeValue(object? value)=>value switch
    {
        null=>new JsonObject{["nullValue"]=null},
        string s=>new JsonObject{["stringValue"]=s},
        bool b=>new JsonObject{["booleanValue"]=b},
        int i=>new JsonObject{["integerValue"]=i.ToString()},
        long l=>new JsonObject{["integerValue"]=l.ToString()},
        decimal d=>new JsonObject{["doubleValue"]=(double)d},
        double d=>new JsonObject{["doubleValue"]=d},
        JsonObject o=>EncodeMap(o),
        IEnumerable<JsonObject> a=>EncodeArray(a),
        _=>new JsonObject{["stringValue"]=Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture)??""}
    };

    private static JsonNode? DecodeValue(JsonNode? value)
    {
        if(value is not JsonObject obj)return null;
        if(obj.ContainsKey("stringValue"))return JsonValue.Create(obj["stringValue"]?.GetValue<string>());
        if(obj.ContainsKey("booleanValue"))return JsonValue.Create(obj["booleanValue"]?.GetValue<bool>()??false);
        if(obj.ContainsKey("integerValue"))return JsonValue.Create(long.TryParse(obj["integerValue"]?.ToString(),out var n)?n:0L);
        if(obj.ContainsKey("doubleValue"))return JsonValue.Create(obj["doubleValue"]?.GetValue<double>()??0d);
        if(obj["mapValue"]?["fields"] is JsonObject fields)return DecodeFields(fields);
        if(obj["arrayValue"]?["values"] is JsonArray values)
        {
            var array=new JsonArray();foreach(var item in values)array.Add(DecodeValue(item));return array;
        }
        return null;
    }

    private static StringContent Json(object payload)=>new(JsonSerializer.Serialize(payload),Encoding.UTF8,"application/json");
    private static string CleanPath(string path)=>string.Join('/',path.Split('/',StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
    private static string FriendlyError(string body)
    {
        try
        {
            var root=JsonNode.Parse(body);var message=root?["error"]?["message"]?.GetValue<string>();
            return message??body;
        }
        catch{return body;}
    }
}
