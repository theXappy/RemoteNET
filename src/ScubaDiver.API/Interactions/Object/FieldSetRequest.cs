namespace ScubaDiver.API.Interactions.Object
{
    public class FieldSetRequest : SessionRequest
    {
        public ulong ObjAddress { get; set; }
        /// <summary>Instead of an address and type: an object or a type. The value is then converted to the field's type</summary>
        public ObjectOrRemoteAddress Target { get; set; }
        public string TypeFullName { get; set; }
        public string FieldName { get; set; }
        public ObjectOrRemoteAddress Value { get; set; }
    }
}