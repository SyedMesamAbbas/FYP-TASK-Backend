using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models
{
    // A topic chosen for a one-to-one make-up class. Script: OneToOneMakeupTopics.sql.
    [Table("Request_Makeup_Topic"), PrimaryKey(nameof(RequestId), nameof(TopicId))]
    public class RequestMakeupTopic
    {
        [Column("request_id")] public int RequestId { get; set; }
        [Column("topic_id")] public int TopicId { get; set; }
    }

    public partial class HouseofTutorContext
    {
        public DbSet<RequestMakeupTopic> RequestMakeupTopics { get; set; } = null!;

        /// <summary>Topics of a make-up class. A moved make-up keeps the ones of the class it was moved from.</summary>
        public async Task<List<int>> MakeupTopicIds(int requestId)
        {
            for (int? id = requestId, hop = 0; id != null && hop < 20; hop++)
            {
                var topics = await RequestMakeupTopics.Where(t => t.RequestId == id)
                    .Select(t => t.TopicId).ToListAsync();
                if (topics.Count > 0) return topics;
                id = await Requests.Where(r => r.RequestId == id && r.MakeupForRequestId != null)
                    .Select(r => r.ParentRequestId).FirstOrDefaultAsync();
            }
            return new List<int>();
        }
    }
}
