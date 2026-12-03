using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InsuranceRefill.Core;

public sealed record FirebaseIdentity(string UserId,string Email,string IdToken,string RefreshToken,int ExpiresIn,string Role="",string Branch="");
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
        using var request=new HttpRequestMessage(HttpMethod.Post,url){Content=Json(payload)};
        using var response=await SendRequestAsync(request,ct,"Firebase sign-in");
        var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firebase sign-in failed: {FriendlyError(body,response.StatusCode)}");
        var root=ParseJsonObject(body,"Firebase sign-in");
        var userId=ReadRequiredString(root,"localId","Firebase sign-in");
        var idToken=ReadRequiredString(root,"idToken","Firebase sign-in");
        var refreshToken=ReadRequiredString(root,"refreshToken","Firebase sign-in");
        var signedInEmail=ReadOptionalString(root,"email")??email;
        var expiresText=ReadOptionalString(root,"expiresIn");
        return new FirebaseIdentity(userId,signedInEmail,idToken,refreshToken,
            int.TryParse(expiresText,out var seconds)?seconds:3600);
    }

    public async Task<FirebaseCloudUserProfile?> GetUserProfileAsync(string userId,string idToken,CancellationToken ct=default)
    {
        var fields=await GetDocumentAsync($"desktopPortalUsers/{userId}",idToken,ct);
        if(fields is null)return null;
        return new FirebaseCloudUserProfile(
            fields["role"]?.GetValue<string>()??"",
            fields["branch"]?.GetValue<string>()??"",
            fields["enabled"]?.GetValue<bool>()??false);
    }

    public async Task<JsonObject?> GetDocumentAsync(string documentPath,string idToken,CancellationToken ct=default)
    {
        var root=await GetJsonResponseAsync($"{DocumentsUrl}/{CleanPath(documentPath)}",idToken,"Firestore document read",ct);
        if(root is null)return null;
        if(root["fields"] is not JsonObject fields)
            throw new InvalidOperationException("Firestore document read returned valid JSON but no fields object. The response cannot be treated as an empty document.");
        return DecodeFields(fields);
    }

    public async Task<IReadOnlyList<FirestoreDocument>> ListDocumentsAsync(string collectionPath,string idToken,CancellationToken ct=default)
    {
        var result=new List<FirestoreDocument>();string? pageToken=null;
        do
        {
            var url=$"{DocumentsUrl}/{CleanPath(collectionPath)}?pageSize=1000";
            if(!string.IsNullOrEmpty(pageToken))url+="&pageToken="+Uri.EscapeDataString(pageToken);
            var root=await GetJsonResponseAsync(url,idToken,"Firestore collection read",ct)??new JsonObject();
            if(root["documents"] is JsonArray docs)
                foreach(var item in docs.OfType<JsonObject>())
                {
                    if(item["fields"] is not JsonObject fields)
                        throw new InvalidOperationException("Firestore collection read contains a document without a valid fields object.");
                    result.Add(new FirestoreDocument(ReadOptionalString(item,"name")??"",DecodeFields(fields)));
                }
            else if(root.ContainsKey("documents"))
                throw new InvalidOperationException("Firestore collection read returned an invalid documents value.");
            pageToken=ReadOptionalString(root,"nextPageToken");
        }while(!string.IsNullOrEmpty(pageToken));
        return result;
    }

    private async Task<JsonObject?> GetJsonResponseAsync(string url,string idToken,string operation,CancellationToken ct)
    {
        for(var attempt=1;attempt<=3;attempt++)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
            using var response=await SendRequestAsync(request,ct,operation);
            var body=await response.Content.ReadAsStringAsync(ct);
            if(response.StatusCode==HttpStatusCode.NotFound)return null;
            if(!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"{operation} failed: {FriendlyError(body,response.StatusCode)}");
            if(string.IsNullOrWhiteSpace(body))
            {
                if(attempt<3){await Task.Delay(TimeSpan.FromMilliseconds(250*attempt),ct);continue;}
                var contentType=response.Content.Headers.ContentType?.ToString()??"(missing)";
                throw new InvalidOperationException($"{operation} returned HTTP {(int)response.StatusCode} with an empty response body after 3 attempts. Content-Type: {contentType}. Endpoint: {url}. Check Firebase project configuration, proxy/firewall inspection, and retry.");
            }
            return ParseJsonObject(body,operation);
        }
        throw new InvalidOperationException($"{operation} failed after retrying an empty Firebase response.");
    }

    public async Task PatchDocumentAsync(string documentPath,JsonObject fields,string idToken,CancellationToken ct=default)
    {
        var payload=new JsonObject{["fields"]=fields.DeepClone()};
        using var request=new HttpRequestMessage(HttpMethod.Patch,$"{DocumentsUrl}/{CleanPath(documentPath)}")
        {Content=Json(payload)};
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
        using var response=await SendRequestAsync(request,ct,"Firestore write");var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firestore write failed: {FriendlyError(body,response.StatusCode)}");
    }

    public async Task<IReadOnlyList<JsonObject>> ReadChunkItemsAsync(string collectionPath,string idToken,CancellationToken ct=default)
    {
        var docs=await ListDocumentsAsync(collectionPath,idToken,ct);var result=new List<JsonObject>();
        foreach(var doc in docs)
        {
            if(doc.Fields["items"] is not JsonArray values)
                throw new InvalidOperationException("A central reference chunk is missing its items array. The downloaded release is incomplete.");
            foreach(var value in values)
            {
                if(value is not JsonObject item)
                    throw new InvalidOperationException("A central reference chunk contains an item in an invalid format. The downloaded release is incomplete.");
                result.Add((JsonObject)item.DeepClone());
            }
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

    public async Task PutStorageObjectAsync(string objectPath,byte[] data,string contentType,string idToken,CancellationToken ct=default)
    {
        if(data.LongLength>10*1024*1024)throw new InvalidOperationException("The cloud snapshot exceeds the 10 MB safety limit.");
        var bucket=options.StorageBucket;
        if(string.IsNullOrWhiteSpace(bucket))throw new InvalidOperationException("Firebase Storage bucket is not configured.");
        var url=$"https://firebasestorage.googleapis.com/v0/b/{Uri.EscapeDataString(bucket)}/o?uploadType=media&name={Uri.EscapeDataString(objectPath)}";
        using var request=new HttpRequestMessage(HttpMethod.Post,url)
        {Content=new ByteArrayContent(data)};
        request.Content.Headers.ContentType=new MediaTypeHeaderValue(contentType);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
        using var response=await SendRequestAsync(request,ct,"Firebase Storage upload");
        var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Firebase Storage upload failed: {FriendlyError(body,response.StatusCode)}");
    }

    public async Task<byte[]> GetStorageObjectAsync(string objectPath,string idToken,CancellationToken ct=default)
    {
        var bucket=options.StorageBucket;
        if(string.IsNullOrWhiteSpace(bucket))throw new InvalidOperationException("Firebase Storage bucket is not configured.");
        var url=$"https://firebasestorage.googleapis.com/v0/b/{Uri.EscapeDataString(bucket)}/o/{Uri.EscapeDataString(objectPath)}?alt=media";
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
        using var response=await SendRequestAsync(request,ct,"Firebase Storage download");
        var body=await response.Content.ReadAsByteArrayAsync(ct);
        if(!response.IsSuccessStatusCode)
        {
            var text=Encoding.UTF8.GetString(body);
            throw new InvalidOperationException($"Firebase Storage download failed: {FriendlyError(text,response.StatusCode)}");
        }
        if(body.LongLength>10*1024*1024)throw new InvalidOperationException("The downloaded cloud snapshot exceeds the 10 MB safety limit.");
        return body;
    }

    public async Task<FirebaseIdentity> AuthenticateLocalUserAsync(
        string userId,string password,string? bootstrapKey=null,CloudCredentialRecord? bootstrapAdmin=null,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(userId)||string.IsNullOrEmpty(password))
            throw new ArgumentException("The local username and password are required for cloud authentication.");
        var response=await PostAuthFunctionAsync("/login",new {userId,password},null,ct);
        if(response.Status==HttpStatusCode.NotFound&&!string.IsNullOrWhiteSpace(bootstrapKey)&&bootstrapAdmin is not null)
        {
            response=await PostAuthFunctionAsync("/bootstrap-admin",new
            {
                bootstrapKey,userId=bootstrapAdmin.UserId,passwordHash=bootstrapAdmin.PasswordHash,
                passwordSalt=bootstrapAdmin.PasswordSalt
            },null,ct);
            if(response.Status==HttpStatusCode.Conflict)
                response=await PostAuthFunctionAsync("/login",new {userId,password},null,ct);
            else if((int)response.Status is >=200 and <300)
                FirebaseDesktopOptions.ClearBootstrapKey();
        }
        EnsureAuthSuccess(response.Status,response.Body,"Central account authentication");
        var authResponse=ParseJsonObject(response.Body,"Central account authentication");
        var customToken=ReadRequiredString(authResponse,"customToken","Central account authentication");
        var user=authResponse["user"] as JsonObject;
        var role=user?["role"]?.GetValue<string>()??"";
        var branch=user?["branch"]?.GetValue<string>()??"";
        return await SignInWithCustomTokenAsync(customToken,userId,role,branch,ct);
    }

    public async Task SyncLocalUsersAsync(string idToken,IReadOnlyList<CloudCredentialRecord> users,CancellationToken ct=default)
    {
        if(users.Count==0)throw new InvalidOperationException("The local account directory is empty; refusing to publish an empty user directory.");
        var payload=new
        {
            users=users.Select(x=>new
            {
                userId=x.UserId,passwordHash=x.PasswordHash,passwordSalt=x.PasswordSalt,
                role=x.Role,approval=x.Approval,branch=x.Branch
            }).ToArray()
        };
        var response=await PostAuthFunctionAsync("/sync-users",payload,idToken,ct);
        EnsureAuthSuccess(response.Status,response.Body,"Central account directory synchronization");
    }

    public async Task<FirebaseIdentity> RefreshIdentityAsync(FirebaseIdentity current,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(current.RefreshToken))
            throw new InvalidOperationException("The cloud session has no refresh token. Sign out and sign in again.");
        var url=$"https://securetoken.googleapis.com/v1/token?key={Uri.EscapeDataString(options.ApiKey)}";
        using var request=new HttpRequestMessage(HttpMethod.Post,url)
        {
            Content=new FormUrlEncodedContent(new Dictionary<string,string>
            {
                ["grant_type"]="refresh_token",["refresh_token"]=current.RefreshToken
            })
        };
        using var response=await SendRequestAsync(request,ct,"Firebase session refresh");
        var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firebase session refresh failed: {FriendlyError(body,response.StatusCode)}");
        var root=ParseJsonObject(body,"Firebase session refresh");
        var idToken=ReadRequiredString(root,"id_token","Firebase session refresh");
        var refreshToken=ReadRequiredString(root,"refresh_token","Firebase session refresh");
        var expires=ReadOptionalString(root,"expires_in");
        return new FirebaseIdentity(ReadRequiredString(root,"user_id","Firebase session refresh"),current.Email,idToken,refreshToken,
            int.TryParse(expires,out var seconds)?seconds:3600,current.Role,current.Branch);
    }

    private async Task<FirebaseIdentity> SignInWithCustomTokenAsync(string customToken,string localUserId,string role,string branch,CancellationToken ct)
    {
        var url=$"https://identitytoolkit.googleapis.com/v1/accounts:signInWithCustomToken?key={Uri.EscapeDataString(options.ApiKey)}";
        using var request=new HttpRequestMessage(HttpMethod.Post,url){Content=Json(new {token=customToken,returnSecureToken=true})};
        using var response=await SendRequestAsync(request,ct,"Firebase custom-token sign-in");
        var body=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException($"Firebase custom-token sign-in failed: {FriendlyError(body,response.StatusCode)}");
        var root=ParseJsonObject(body,"Firebase custom-token sign-in");
        var uid=ReadRequiredString(root,"localId","Firebase custom-token sign-in");
        return new FirebaseIdentity(uid,localUserId,ReadRequiredString(root,"idToken","Firebase custom-token sign-in"),
            ReadRequiredString(root,"refreshToken","Firebase custom-token sign-in"),
            int.TryParse(ReadOptionalString(root,"expiresIn"),out var seconds)?seconds:3600,role,branch);
    }

    private async Task<(HttpStatusCode Status,string Body)> PostAuthFunctionAsync(string path,object payload,string? idToken,CancellationToken ct)
    {
        var baseUrl=options.AuthFunctionUrl;
        if(string.IsNullOrWhiteSpace(baseUrl))throw new InvalidOperationException("Central authentication endpoint is not configured.");
        using var request=new HttpRequestMessage(HttpMethod.Post,baseUrl.TrimEnd('/')+path){Content=Json(payload)};
        if(!string.IsNullOrWhiteSpace(idToken))request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",idToken);
        using var response=await SendRequestAsync(request,ct,"Central authentication service");
        return(response.StatusCode,await response.Content.ReadAsStringAsync(ct));
    }

    private static void EnsureAuthSuccess(HttpStatusCode status,string body,string operation)
    {
        if((int)status is >=200 and <300)return;
        string message;
        try{message=JsonNode.Parse(body)?["error"]?.GetValue<string>()??$"HTTP {(int)status} ({status}).";}
        catch{message=FriendlyError(body,status);}
        throw new InvalidOperationException($"{operation} failed: {message}");
    }

    private async Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request,CancellationToken ct,string operation)
    {
        try
        {
            return await _http.SendAsync(request,ct);
        }
        catch(HttpRequestException ex)
        {
            throw new InvalidOperationException($"{operation} could not reach Firebase. Check the internet connection, firewall or proxy settings, then try again.",ex);
        }
        catch(TaskCanceledException ex) when(!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{operation} timed out while waiting for Firebase. Check the connection and try again.",ex);
        }
    }

    private static StringContent Json(object payload)=>new(JsonSerializer.Serialize(payload),Encoding.UTF8,"application/json");
    private static string CleanPath(string path)=>string.Join("/",path.Split('/',StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
    private static JsonObject ParseJsonObject(string body,string operation)
    {
        if(string.IsNullOrWhiteSpace(body))
            throw new InvalidOperationException($"{operation} returned an empty response body. Check the internet connection, Firebase endpoint, and sign-in session, then try again.");
        try
        {
            return JsonNode.Parse(body) as JsonObject
                ?? throw new InvalidOperationException($"{operation} returned JSON in an unexpected format. A JSON object was expected.");
        }
        catch(System.Text.Json.JsonException)
        {
            var looksLikeHtml=body.TrimStart().StartsWith("<",StringComparison.Ordinal);
            var detail=looksLikeHtml?"The server returned an HTML page instead of JSON (often caused by a proxy, captive portal, or incorrect endpoint).":"The server response is not valid JSON."; 
            throw new InvalidOperationException($"{operation} failed. {detail} Check the internet connection and Firebase configuration, then try again.");
        }
    }

    private static string ReadRequiredString(JsonObject root,string name,string operation)
    {
        var value=ReadOptionalString(root,name);
        if(string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{operation} response is missing the required {name} value.");
        return value;
    }

    private static string? ReadOptionalString(JsonObject root,string name)
    {
        if(root[name] is not JsonValue value||!value.TryGetValue<string>(out var text))return null;
        return text;
    }

    private static string FriendlyError(string body,HttpStatusCode status)
    {
        if(string.IsNullOrWhiteSpace(body))return $"HTTP {(int)status} ({status}); the server returned an empty error response.";
        try
        {
            var root=JsonNode.Parse(body);
            var message=root?["error"]?["message"]?.GetValue<string>();
            if(!string.IsNullOrWhiteSpace(message))return message;
            return $"HTTP {(int)status} ({status}).";
        }
        catch
        {
            return body.TrimStart().StartsWith("<",StringComparison.Ordinal)
                ?$"HTTP {(int)status} ({status}); the server returned an HTML page instead of a Firebase error."
                :$"HTTP {(int)status} ({status}); the server returned a non-JSON error response.";
        }
    }
}
