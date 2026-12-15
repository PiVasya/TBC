namespace tbc.Models.DTO
{
    public class ContainerDto
    {
        public string Id { get; set; } = string.Empty;      // Docker ID
        public string Name { get; set; } = string.Empty;    // имя контейнера (без ведущего '/')
        public string Image { get; set; } = string.Empty;   // образ
        public string Status { get; set; } = string.Empty;  // состояние: running, exited и т.п.
    }
}
